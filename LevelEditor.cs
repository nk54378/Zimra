using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raylib_cs;

namespace RhythmGameUI
{
#if DEV_TOOLS
    /// <summary>
    /// In-game level editor (F1 while playing).
    /// Pick a tool, click on the stave to place things, drag to move them, then Ctrl/Cmd+S to save.
    /// Everything is snapped to the beat grid and written as Bar / Beat / StaffStep, the same format as the hand-written JSON.
    /// </summary>
    class LevelEditor
    {
        // =====================================================================
        //  Public surface used by the game
        // =====================================================================
        public bool IsOpen { get; set; }
        public bool Paused { get; private set; } = true;
        public bool Dirty { get; private set; }
        public bool HasLevel => root != null;
        public string JsonPath { get; private set; } = "";
        public int PanelWidth => 480;

        /// <summary>True when keyboard keys belong to the editor rather than the piano input.</summary>
        public bool WantsKeyboard => IsOpen && (focusId != null || Paused);

        public bool OwnsMouse(Vector2 m) => IsOpen && (m.X >= PanelX || m.Y > TopBarBottom);

        public void Init() { }

        public void Toggle()
        {
            IsOpen = !IsOpen;
            if (IsOpen) { Paused = true; Status("Editor open. Pick a tool and click on the stave."); }
            focusId = null;
            dragging = false;
        }

        // =====================================================================
        //  State
        // =====================================================================
        // --- REPLACE THE ENUM AND BRUSH SETTINGS ---
        enum Tool { Select, Sprite, Text, Colour, FX, Stave, Particles, Gradient, Rhythm }
        enum Kind { Int, Num, Bool, Str, Color, Enum, Texture, Text }
        record Field(string Name, Kind Kind, object? Default, double Step = 1, string[]? Options = null, string? Label = null);

        // Rhythm brush settings
        string rhythmAction = "Pattern"; // "Off", "Default", "Pattern", "Manual"
        string rhythmPattern = "1, 2, 3.5, 4";
        double rhythmStrength = 1.0;

        static readonly string[] RhythmModes = { "Default", "Pattern", "Off" };
        static readonly (string label, string pattern)[] RhythmPresets =
        {
            ("4/4 Standard", "1, 2, 3, 4"),
            ("Drum & Bass",  "1, 2, 3.5, 4"),
            ("Halftime",     "1, 3"),
            ("Off-Beat",     "1.5, 2.5, 3.5, 4.5"),
            ("Tresillo",     "1, 2.5, 4")
        };

        JsonObject? root;
        JsonArray Events => (JsonArray)root!["Events"]!;
        readonly List<string> undo = new(), redo = new();
        int selected = -1; // Primary / anchor selection
        readonly HashSet<int> multiSelected = new();

        bool IsSelected(int index) => index >= 0 && multiSelected.Contains(index);
        List<JsonObject> SelectedObjects => multiSelected
            .Where(i => i >= 0 && i < Events.Count)
            .OrderBy(i => i)
            .Select(i => Events[i] as JsonObject)
            .Where(o => o != null)
            .ToList()!;

        // Timeline marquee box-selection state
        bool marqueeActive, marqueeAdditive;
        Vector2 marqueeStart;

        // Per-event snapshot when dragging one or more selected events
        readonly Dictionary<int, (int bar, double beat, double? leaveBeats, int step, float x, float y)> dragStarts = new();
        Tool tool = Tool.Select;
        // Straight grid, and the triplet grid (T or the Triplet button). 1/6 and 1/12 are triplet semiquavers and
        // triplet demisemiquavers; add values here (e.g. 1.0 / 9) if you want other subdivisions.
        static readonly double[] StraightSnaps = { 1, 0.5, 0.25, 0.125 };
        static readonly string[] StraightLabels = { "1", "1/2", "1/4", "1/8" };
        static readonly double[] TripletSnaps = { 1, 1.0 / 3, 1.0 / 6, 1.0 / 12 };
        static readonly string[] TripletLabels = { "1", "1/3", "1/6", "1/12" };
        bool tripletSnap;
        double[] SnapOptions => tripletSnap ? TripletSnaps : StraightSnaps;
        string[] SnapLabels => tripletSnap ? TripletLabels : StraightLabels;
        int snapIndex = 1;

        void SetTripletSnap(bool on)
        {
            tripletSnap = on;
            Status($"Snap: {SnapLabels[snapIndex]} beat" + (on ? " (triplets)" : ""));
        }

        /// <summary>
        /// Changes tool. Picking a placement tool always means "add something new", so the selection is dropped and
        /// the panel shows that tool's brush instead of the last object's properties.
        /// </summary>
        void ClearSelection()
        {
            selected = -1;
            multiSelected.Clear();
            paletteFor = null;
            focusId = null;
        }

        void SetTool(Tool t)
        {
            CommitFocus();
            if (t != tool) propScroll = 0;
            tool = t;
            paletteFor = null;
            if (t != Tool.Select) ClearSelection();
        }

        /// <summary>Selects an event. With toggle=true (Ctrl/Cmd+Click), adds or removes it from the multi-selection.</summary>
        void SelectEvent(int index, bool toggle = false)
        {
            if (tool != Tool.Select) { tool = Tool.Select; propScroll = 0; }
            focusId = null;
            if (toggle)
            {
                if (!multiSelected.Add(index)) multiSelected.Remove(index);
                selected = multiSelected.Contains(index) ? index : (multiSelected.Count > 0 ? multiSelected.Max() : -1);
                paletteFor = null;
                propScroll = 0;
            }
            else
            {
                if (index != selected || multiSelected.Count != 1) { paletteFor = null; propScroll = 0; }
                multiSelected.Clear();
                multiSelected.Add(index);
                selected = index;
            }
        }

        /// <summary>Shift+Click in the EVENTS list selects every row between the anchor and targetRow.</summary>
        void SelectListRange(int targetRow)
        {
            if (tool != Tool.Select) { tool = Tool.Select; propScroll = 0; }
            int anchorRow = eventTimes.FindIndex(e => e.index == selected);
            if (anchorRow < 0) { SelectEvent(eventTimes[targetRow].index); return; }

            if (!Ctrl) multiSelected.Clear();
            int lo = Math.Min(anchorRow, targetRow), hi = Math.Max(anchorRow, targetRow);
            for (int r = lo; r <= hi; r++) multiSelected.Add(eventTimes[r].index);
            selected = eventTimes[targetRow].index;
            paletteFor = null;
            focusId = null;
        }

        // Brush settings for new objects
        string brushTexture = "arrow";
        float brushScale = 1f;
        bool brushStatic;
        string brushColor = "#FFFFFF";
        bool brushAdditive = false;
        bool colorIsPulse = false;
        string pulseTarget = "Background";
        string pulseColor = "#0038A8";
        bool pulseAdditive = false;
        double pulseIn = 0.1, pulseHold = 0, pulseOut = 0.7;
        double colourDuration = 1;
        string staveToolTarget = "Bass Clef";
        int brushKeySig = 0;
        bool brushKeyMinor = false;
        string brushAccidental = "Sharp";
        static readonly string[] StaveTargets = { "Bass Clef", "Backdrop", "Low Guide", "High Guide", "Key Hints", "Key Change", "Spell Note" };
        static readonly string[] AccidentalOpts = { "Sharp", "Flat", "Natural" };
        string fxName = "Motion Blur";
        bool fxIsPulse = false;
        double fxIntensity = 0.7;
        double fxAngle = 0.0;
        int fxFilterMode = 0; // 0 = Gray, 1 = Sepia, 2 = Negative

        // Particle brush settings
        string partShape = "Circle";
        string partSource = "Point";
        bool partIsStream = false;
        int partCount = 28;
        double partSpeed = 240;
        double partAngle = -90;
        double partSpread = 60;
        double partSize = 10;
        double partLifetime = 0.9;
        double partGravity = 0;
        double partOpacity = 0.9;
        string partColor = "#50D2FF";
        string partEndColor = "#FF00AA";
        bool partUseEndColor = false;
        bool partAdditive = true;
        bool partStatic = false;
        double partDurationBeats = 2.0;

        static readonly string[] ParticleShapes = { "Circle", "Spark", "Star", "Diamond", "Triangle", "Square", "Ring", "Note", "Hexagon", "Plus", "Cross" };
        static readonly string[] ParticleSources = { "Point", "HitLine", "BottomEdge", "TopEdge", "LeftEdge", "RightEdge", "FullScreen", "Character" };

        // Gradient brush settings
        string gradStyle = "Floor Glow";
        string gradLayer = "Behind Stave";
        bool gradIsPulse = false;
        string gradColor = "#FF8C00";
        string gradEndColor = "#FA3834";
        bool gradUseEndColor = false;
        double gradOpacity = 0.65;
        double gradSize = 0.45;
        double gradBeatPulse = 0.25;
        bool gradAdditive = false;
        int gradSpanBars = 4;

        static readonly string[] GradientStyles = { "Floor Glow", "Bottom", "Top", "Left", "Right", "Top & Bottom", "Edges", "Full Vertical", "Full Horizontal" };
        static readonly string[] GradientLayers = { "Behind Stave", "Above Stave", "Foreground" };

        static readonly string[] DiffShortNames = { "Ripple", "Pulse", "Surge", "Shock" };
        static readonly Color[] DiffTints = { Theme.Perfect, Theme.Good, Theme.Okay, Theme.Accent };
        readonly bool[] brushDiffs = { true, true, true, true }; // Default: applies to ALL difficulties

        static bool[] GetEventDiffs(JsonObject o)
        {
            var res = new[] { true, true, true, true };
            if (o["Diffs"] is JsonArray arr && arr.Count > 0)
            {
                res = new[] { false, false, false, false };
                foreach (var item in arr)
                {
                    if (item != null && int.TryParse(item.ToString(), out int d) && d >= 0 && d < 4)
                        res[d] = true;
                }
            }
            return res;
        }

        static void SetEventDiffs(JsonObject o, bool[] diffs)
        {
            if (diffs.All(b => b) || diffs.All(b => !b))
            {
                o.Remove("Diffs");
                return;
            }
            var arr = new JsonArray();
            for (int i = 0; i < 4; i++)
                if (diffs[i]) arr.Add(i);
            o["Diffs"] = arr;
        }

        static bool DiffsOverlap(JsonObject o, bool[] mask)
        {
            var eDiffs = GetEventDiffs(o);
            for (int i = 0; i < 4; i++)
                if (eDiffs[i] && mask[i]) return true;
            return false;
        }

        float DrawDiffSelector(int x, float y, int w, bool[] flags, Vector2 mouse, Rectangle clip, Action? onChanged = null)
        {
            return Row(x, y, w, "Difficulties", () =>
            {
                float rx = x + 140, rw = w - 140;
                float gap = 4f, allW = 40f;
                float btnW = (rw - allW - gap * 4) / 4f;

                for (int i = 0; i < 4; i++)
                {
                    var r = new Rectangle(rx + i * (btnW + gap), y, btnW, 32);
                    bool on = flags[i];
                    bool hov = Clickable(r, mouse, clip);
                    Color tint = DiffTints[i];

                    Raylib.DrawRectangleRounded(r, 0.3f, 6, on ? Theme.WithAlpha(tint, 0.28f) : new Color(26, 28, 44, 255));
                    Raylib.DrawRectangleRoundedLinesEx(r, 0.3f, 6, on ? 2f : 1f, on ? tint : hov ? Color.White : new Color(70, 74, 100, 255));
                    Ui.TextCentered(DiffShortNames[i], r.X + r.Width / 2, r.Y + 7, 16, on ? tint : Theme.TextFaint, Ui.Body);

                    if (hov && Raylib.IsMouseButtonPressed(MouseButton.Left))
                    {
                        if (!on || flags.Count(b => b) > 1)
                        {
                            flags[i] = !on;
                            onChanged?.Invoke();
                        }
                    }
                }

                var allRect = new Rectangle(rx + 4 * (btnW + gap), y, allW, 32);
                bool allOn = flags.All(b => b);
                bool allHov = Clickable(allRect, mouse, clip);
                Raylib.DrawRectangleRounded(allRect, 0.3f, 6, allOn ? Theme.WithAlpha(Theme.Accent, 0.28f) : new Color(26, 28, 44, 255));
                Raylib.DrawRectangleRoundedLinesEx(allRect, 0.3f, 6, allOn ? 2f : 1f, allOn ? Theme.Accent : allHov ? Color.White : new Color(70, 74, 100, 255));
                Ui.TextCentered("All", allRect.X + allRect.Width / 2, allRect.Y + 7, 16, allOn ? Theme.Text : Theme.TextDim, Ui.Body);

                if (allHov && Raylib.IsMouseButtonPressed(MouseButton.Left))
                {
                    for (int i = 0; i < 4; i++) flags[i] = true;
                    onChanged?.Invoke();
                }
            });
        }

        // Widgets
        string? focusId;
        int frame, focusFrame;
        string focusBuffer = "";
        Action<string>? focusCommit;
        string? paletteFor;
        float propScroll, listScroll;
        bool showHelp;

        // Dragging
        bool dragging, dragUndoPushed, dragIsMarker;
        Vector2 dragStartMouse;
        float dragStartTime;

        // Rebuild requests
        bool rebuildRequested;
        float rebuildTime;

        // Status line
        string status = "";
        float statusTimer;

        // Cached timing of every event (rebuilt when the JSON changes)
        int version, cachedVersion = -1;
        readonly List<(int index, float time)> eventTimes = new();
        string[] assets = Array.Empty<string>();

        static readonly string[] Palette =
        {
            "#FFFFFF", "#FA3834", "#0038A8", "#001F5E", "#0024C4", "#50D2FF",
            "#B9F2FF", "#6EEB78", "#FFD040", "#FF8C00", "#FF00AA", "#000000"
        };

        static readonly string[] Targets = { "Background", "Stave", "Notes", "Floor", "Note", "Decoration" };

        /// <summary>Every visual effect the game knows. Add new effects here and they appear in the FX tool and the properties.</summary>
        static readonly string[] Effects = { "Motion Blur", "God Rays", "Chromatic Aberration", "Pixelation", "Color Filter", "Bloom", "Radial Ripple" };
        static readonly string[] FilterModes = { "Gray", "Sepia", "Negative" };
        static readonly HashSet<string> GameTextures = new(StringComparer.OrdinalIgnoreCase)
        {
            "crotchet_head", "minim_head", "semibreve_head", "rest_whole", "rest_half", "rest_quarter", "rest_eighth",
            "treble_clef", "bass_clef", "sharp", "flat", "natural"
        };

        

        static readonly JsonSerializerOptions SaveOptions = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping   // keeps apostrophes and accents readable in lyrics
        };

        // ---------------- Field schema per event type ----------------
        static readonly Field[] TimingFields =
        {
            new("Bar", Kind.Int, 1), new("Beat", Kind.Num, 1.0, 0.25),
        };

        static readonly Dictionary<string, Field[]> Schema = new()
        {
            ["SpawnDecoration"] = new Field[]
            {
                new("TextureName", Kind.Texture, "arrow", Label: "Texture"), new("ID", Kind.Str, "", Label: "ID"),
                new("StaffStep", Kind.Int, 0), new("XOffset", Kind.Num, 0.0, 5), new("YOffset", Kind.Num, 0.0, 5),
                new("Scale", Kind.Num, 1.0, 0.1), new("Rotation", Kind.Num, 0.0, 15), new("ColorHex", Kind.Color, "#FFFFFF", Label: "Colour"),
                new("IsAdditive", Kind.Bool, false, Label: "Additive"),
                new("SpinSpeed", Kind.Num, 0.0, 15), new("BobSpeed", Kind.Num, 0.0, 0.5), new("BobAmplitude", Kind.Num, 0.0, 2),
                new("IsStatic", Kind.Bool, false), new("FollowStave", Kind.Bool, false),
                new("LeaveBar", Kind.Int, null), new("LeaveBeat", Kind.Num, null, 0.25),
                new("FadeInBeats", Kind.Num, null, 0.25), new("FadeOutBeats", Kind.Num, null, 0.25),
            },
            ["SpawnText"] = new Field[]
            {
                new("Text", Kind.Text, ""), new("ID", Kind.Str, "", Label: "ID"), new("FontSize", Kind.Int, 40, 2),
                new("ColorHex", Kind.Color, "#FFFFFF", Label: "Colour"), new("OutlineThickness", Kind.Int, 0),
                new("IsAdditive", Kind.Bool, false, Label: "Additive"),
                new("OutlineColorHex", Kind.Color, "#000000", Label: "Outline"), new("IsBold", Kind.Bool, false),
                new("IsUnderlined", Kind.Bool, false), new("IsStatic", Kind.Bool, true),
                new("XOffset", Kind.Num, 0.0, 5), new("YOffset", Kind.Num, 0.0, 5),
                new("LeaveBar", Kind.Int, null), new("LeaveBeat", Kind.Num, null, 0.25),
                new("FadeInBeats", Kind.Num, null, 0.25), new("FadeOutBeats", Kind.Num, null, 0.25),
            },
            ["SpawnParticles"] = new Field[]
            {
                new("ParticleShape", Kind.Enum, "Circle", Options: ParticleShapes, Label: "Shape"),
                new("ParticleSource", Kind.Enum, "Point", Options: ParticleSources, Label: "Source"),
                new("ColorHex", Kind.Color, "#50D2FF", Label: "Start colour"),
                new("EndColorHex", Kind.Color, null, Label: "End colour"),
                new("ParticleOpacity", Kind.Num, 0.9, 0.05, Label: "Opacity"),
                new("IsAdditive", Kind.Bool, true, Label: "Additive glow"),
                new("ParticleCount", Kind.Int, 28, 4, Label: "Count"),
                new("Angle", Kind.Num, -90.0, 15, Label: "Direction (deg)"),
                new("ParticleSpread", Kind.Num, 60.0, 15, Label: "Spread (deg)"),
                new("ParticleSpeed", Kind.Num, 240.0, 20, Label: "Speed (px/s)"),
                new("ParticleSize", Kind.Num, 10.0, 1, Label: "Size (px)"),
                new("ParticleLifetime", Kind.Num, 0.9, 0.1, Label: "Lifetime (s)"),
                new("ParticleGravity", Kind.Num, 0.0, 50, Label: "Gravity"),
                new("DurationBeats", Kind.Num, 0.0, 0.25, Label: "Stream beats"),
                new("IsStatic", Kind.Bool, false, Label: "Screen space"),
                new("FollowStave", Kind.Bool, false, Label: "Follow stave"),
                new("XOffset", Kind.Num, 0.0, 10, Label: "X offset"),
                new("YOffset", Kind.Num, 0.0, 10, Label: "Y offset"),
            },
            ["SpawnGradient"] = new Field[]
            {
                new("GradientStyle", Kind.Enum, "Floor Glow", Options: GradientStyles, Label: "Style"),
                new("GradientLayer", Kind.Enum, "Behind Stave", Options: GradientLayers, Label: "Layer"),
                new("ColorHex", Kind.Color, "#FF8C00", Label: "Colour 1"),
                new("EndColorHex", Kind.Color, null, Label: "Colour 2"),
                new("GradientOpacity", Kind.Num, 0.65, 0.05, Label: "Opacity"),
                new("GradientSize", Kind.Num, 0.45, 0.05, Label: "Size (0-1)"),
                new("GradientBeatPulse", Kind.Num, 0.0, 0.1, Label: "Beat pulse"),
                new("IsAdditive", Kind.Bool, false, Label: "Additive glow"),
                new("LeaveBar", Kind.Int, null), new("LeaveBeat", Kind.Num, null, 0.25),
                new("FadeInBeats", Kind.Num, 0.5, 0.25), new("HoldBeats", Kind.Num, null, 0.25), new("FadeOutBeats", Kind.Num, 0.5, 0.25),
            },
            ["SetRhythm"] = new Field[]
            {
                new("RhythmMode", Kind.Enum, "Pattern", Options: RhythmModes, Label: "Mode"),
                new("RhythmPattern", Kind.Text, "1, 2, 3.5, 4", Label: "Bar beats"),
                new("PulseStrength", Kind.Num, 1.0, 0.1, Label: "Strength"),
            },
            ["ManualPulse"] = new Field[]
            {
                new("PulseStrength", Kind.Num, 1.0, 0.1, Label: "Strength"),
            },
            ["PulseColor"] = new Field[]
            {
                new("Target", Kind.Enum, "Background", Options: Targets), new("ColorHex", Kind.Color, "#FFFFFF", Label: "Colour"),
                new("IsAdditive", Kind.Bool, false, Label: "Additive"),
                new("FadeInBeats", Kind.Num, 0.1, 0.1), new("HoldBeats", Kind.Num, 0.0, 0.25), new("FadeOutBeats", Kind.Num, 0.7, 0.1),
                new("TargetBar", Kind.Int, null), new("TargetBeat", Kind.Num, null, 0.25), new("TargetStaffStep", Kind.Int, null),
                new("TargetID", Kind.Str, null, Label: "Target ID"),
            },
            ["AnimateColor"] = new Field[]
            {
                new("Target", Kind.Enum, "Background", Options: Targets), new("ColorHex", Kind.Color, "#FFFFFF", Label: "Colour"),
                new("IsAdditive", Kind.Bool, false, Label: "Additive"),
                new("DurationBeats", Kind.Num, 1.0, 0.25), new("TargetID", Kind.Str, null, Label: "Target ID"),
            },
            ["AnimateDecoration"] = new Field[]
            {
                new("ID", Kind.Str, "", Label: "Target ID"), new("DurationBeats", Kind.Num, 2.0, 0.25),
                new("IsAdditive", Kind.Bool, false, Label: "Additive"),
                new("XOffset", Kind.Num, null, 5), new("YOffset", Kind.Num, null, 5), new("Scale", Kind.Num, null, 0.1),
                new("Rotation", Kind.Num, null, 15), new("ColorHex", Kind.Color, null, Label: "Colour"),
            },
            ["ToggleBassClef"] = new Field[] { new("ToggleState", Kind.Bool, true, Label: "Bass clef on") },
            ["ToggleStaveBackdrop"] = new Field[] { new("ToggleState", Kind.Bool, true, Label: "Backdrop on") },
            ["ToggleLowNoteGuide"] = GuideFields("Low guide on"),
            ["ToggleHighNoteGuide"] = GuideFields("High guide on"),
            ["ToggleKeyHints"] = new Field[] { new("ToggleState", Kind.Bool, true, Label: "Key hints on") },
            ["ToggleBeatPulse"] = new Field[] { new("ToggleState", Kind.Bool, true, Label: "Auto pulse on") },
            ["AnimateEffect"] = new Field[] { 
                new("EffectName", Kind.Enum, "Motion Blur", Options: Effects, Label: "Effect"),
                new("Intensity", Kind.Num, 0.7, 0.05),
                new("Angle", Kind.Num, 0.0, 15, Label: "Angle (deg)"),
                new("FilterMode", Kind.Int, 0, Options: FilterModes, Label: "Filter"),
                new("DurationBeats", Kind.Num, 1.0, 0.25)
            },
            ["PulseEffect"] = new Field[] { 
                new("EffectName", Kind.Enum, "Motion Blur", Options: Effects, Label: "Effect"),
                new("Intensity", Kind.Num, 0.7, 0.05),
                new("Angle", Kind.Num, 0.0, 15, Label: "Angle (deg)"),
                new("FilterMode", Kind.Int, 0, Options: FilterModes, Label: "Filter"),
                new("FadeInBeats", Kind.Num, 0.1, 0.1), new("HoldBeats", Kind.Num, 0.0, 0.25), new("FadeOutBeats", Kind.Num, 0.7, 0.1),
            },
            ["KeyChange"] = new Field[]
            {
                new("KeySignature", Kind.Int, 0, 1, Label: "Key (-7..+7)"),
                new("IsMinor", Kind.Bool, false, Label: "Minor key"),
            },
            ["SpellNote"] = new Field[]
            {
                new("Accidental", Kind.Enum, "Sharp", Options: AccidentalOpts, Label: "Accidental"),
                new("TargetPitch", Kind.Int, null, 1, Label: "MIDI pitch"),
            },
        };

        /// <summary>Guide toggles: on/off plus the effects played when it switches (blank = default: shake and burst when
        /// switching off, nothing when switching on).</summary>
        static Field[] GuideFields(string label) => new Field[]
        {
            new("ToggleState", Kind.Bool, false, Label: label),
            new("GuideShake", Kind.Num, 12.0, 2, Label: "Shake (0 = none)"),
            new("GuideBurst", Kind.Bool, true, Label: "Particle burst"),
            new("GuideFlash", Kind.Bool, false, Label: "Ring flash"),
        };

        static readonly Field[] LevelFields =
        {
            new("SongName", Kind.Str, ""), new("Author", Kind.Str, ""), new("Genre", Kind.Str, ""),
            new("Tip", Kind.Text, "", Label: "Level Tip"),
            new("PreviewImage", Kind.Str, "", Label: "Scene Image"), 
            new("LocationName", Kind.Str, "", Label: "Location Name"),
            new("InitialBassClef", Kind.Bool, false, Label: "Start w/ Bass Clef"),
            new("InitialLowNoteGuide", Kind.Bool, false, Label: "Low Note Guide"),
            new("InitialHighNoteGuide", Kind.Bool, false, Label: "High Note Guide"),
            new("InitialKeyHints", Kind.Bool, true, Label: "Key Sig Hints"),
            new("InitialBackground", Kind.Texture, "bg_default", Label: "Background"),
            new("InitialBackgroundColorHex", Kind.Color, "#001133", Label: "BG colour"),
            new("InitialFloor", Kind.Texture, "floor_default", Label: "Floor"),
            new("InitialFloorColorHex", Kind.Color, "Light Background", Label: "Floor colour"),
            new("InitialStaveColorHex", Kind.Color, "#FFFFFF99", Label: "Stave colour"),
            new("InitialNoteColorHex", Kind.Color, "#FFFFFF", Label: "Note colour"),
            new("AudioSyncOffset", Kind.Num, 0.0, 0.01, Label: "Audio offset"),
            new("Triplets", Kind.Enum, "Auto", Options: new[] { "Auto", "Off" }, Label: "Triplets"),
        };

        // =====================================================================
        //  Layout
        // =====================================================================
        static int ScreenW => Raylib.GetScreenWidth();
        static int ScreenH => Raylib.GetScreenHeight();
        int PanelX => ScreenW - PanelWidth;
        const int TopBarBottom = 130;
        const int StripTop = 136;
        const int RulerHeight = 22;
        const int LaneHeight = 22;
        const int LaneCount = 4;
        const int StripHeight = RulerHeight + LaneHeight * LaneCount; // 110px total
        const int LaneHeaderW = 84;
        int ListTop => ScreenH - 330;

        static readonly string[] LaneNames = { "Objects", "Colour", "FX", "Rhythm" };
        static readonly Color[] LaneColors =
        {
            new(80, 210, 255, 255),  // Objects (Sprites, Text, Animate)
            new(255, 160, 64, 255),  // Colour & Gradients
            new(180, 110, 255, 255), // FX & Particles
            new(110, 235, 120, 255), // Rhythm & Clefs
        };
        readonly bool[] laneVisible = { true, true, true, true };
        List<int>? pendingCycleStack;

        static int EventLane(JsonObject o) => Type(o) switch
        {
            "SpawnDecoration" or "SpawnArrow" or "SpawnText" or "AnimateDecoration" => 0,
            "AnimateColor" or "PulseColor" or "SpawnGradient" => 1,
            "AnimateEffect" or "PulseEffect" or "SpawnParticles" => 2,
            "ToggleBassClef" or "ToggleStaveBackdrop" or "ToggleLowNoteGuide" or "ToggleHighNoteGuide" or "ToggleKeyHints" or "ToggleBeatPulse" or "SetRhythm" or "ManualPulse" or "KeyChange" or "SpellNote" => 3,
            _ => 0
        };

        // =====================================================================
        //  Loading / saving
        // =====================================================================
        public void OpenLevel(string path)
        {
            try
            {
                JsonObject data = File.Exists(path)
                    ? JsonNode.Parse(File.ReadAllText(path), null, LevelJson.Document) as JsonObject
                        ?? throw new InvalidDataException("Level must be a JSON object.")
                    : new JsonObject
                    {
                        ["SongName"] = Path.GetFileNameWithoutExtension(path),
                        ["InitialBackground"] = "bg_default",
                        ["InitialBackgroundColorHex"] = "#001133",
                        ["InitialStaveColorHex"] = "#FFFFFF99",
                        ["InitialNoteColorHex"] = "#FFFFFF",
                        ["Events"] = new JsonArray()
                    };
                if (data["Events"] is not JsonArray) data["Events"] = new JsonArray();
                root = data;
                JsonPath = path;
                ClearSelection();
                undo.Clear(); redo.Clear();
                Dirty = false;
                focusId = null;
                version++;
                ScanAssets();
                // Mostly-triplet songs start on the triplet grid
                var ch = Program.CurrentChart;
                int playable = Math.Max(1, ch.Symbols.Count(x => x.IsPlayable));
                tripletSnap = ch.Symbols.Count(x => x.IsPlayable && x.IsTriplet) * 4 >= playable;
                Status(File.Exists(path) ? "Loaded " + Path.GetFileName(path) : "New level: " + Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                root = null;
                Status("Load failed: " + ex.Message);
            }
        }

        void ScanAssets()
        {
            var found = new List<string>();
            foreach (var dir in new[] { "Assets", Path.Combine("Assets", "Decorations") })
            {
                if (!Directory.Exists(dir)) continue;
                found.AddRange(Directory.GetFiles(dir, "*.png")
                    .Select(p => Path.GetFileNameWithoutExtension(p)!)
                    .Where(n => !GameTextures.Contains(n) && !n.StartsWith("bg_", StringComparison.OrdinalIgnoreCase) &&
                                !n.Contains("background", StringComparison.OrdinalIgnoreCase)));
            }
            found.AddRange(ProceduralDecorations.Names);
            assets = found.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToArray();
            if (assets.Length > 0 && !assets.Contains(brushTexture)) brushTexture = assets.Contains("arrow") ? "arrow" : assets[0];
        }

        public string GetPreviewJson() => root!.ToJsonString(SaveOptions);

        public bool TakeRebuildRequest(out string json, out float time)
        {
            json = ""; time = 0;
            if (!rebuildRequested || root == null) return false;
            rebuildRequested = false;
            json = GetPreviewJson();
            time = rebuildTime;
            return true;
        }

        void RequestRebuild(float at)
        {
            rebuildRequested = true;
            rebuildTime = at;
        }

        void Save()
        {
            if (root == null) return;
            try
            {
                // Sort events by musical time so the file reads top-to-bottom like the song.
                var chart = Program.CurrentChart;
                JsonNode? keepAnchor = SelectedNode;
                var keepSet = multiSelected.Where(i => i >= 0 && i < Events.Count).Select(i => Events[i]).ToHashSet();
                var sorted = Events.Select((n, i) => (n, i, t: EventTime(n as JsonObject, chart))).OrderBy(x => x.t).ThenBy(x => x.i).Select(x => x.n).ToList();
                Events.Clear();
                foreach (var n in sorted) Events.Add(n);
                multiSelected.Clear();
                for (int i = 0; i < sorted.Count; i++) if (keepSet.Contains(sorted[i])) multiSelected.Add(i);
                selected = keepAnchor == null ? (multiSelected.Count > 0 ? multiSelected.Max() : -1) : sorted.IndexOf(keepAnchor);
                version++;

                string json = Reindent(root.ToJsonString(SaveOptions));
                string full = Path.GetFullPath(JsonPath);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                string temp = full + ".tmp";
                File.WriteAllText(temp, json);
                if (File.Exists(full)) File.Copy(full, full + ".bak", true);
                File.Move(temp, full, true);
                Dirty = false;
                Status($"Saved {Path.GetFileName(full)} ({Events.Count} events, backup in .bak)");
                RequestRebuild(Program.SongTime);
            }
            catch (Exception ex) { Status("Save failed: " + ex.Message); }
        }

        /// <summary>System.Text.Json indents with 2 spaces; the hand-written levels use 4.</summary>
        static string Reindent(string json)
        {
            var sb = new StringBuilder();
            foreach (var line in json.Split('\n'))
            {
                int n = 0;
                while (n < line.Length && line[n] == ' ') n++;
                sb.Append(' ', n * 2).Append(line.AsSpan(n)).Append('\n');
            }
            return sb.ToString();
        }

        // =====================================================================
        //  Undo / change tracking
        // =====================================================================
        // While a colour is being dragged in the picker, the whole drag is one undo step and the level is only
        // rebuilt a few times a second (a rebuild every frame would stutter).
        bool batching, batchRebuild;
        double lastBatchRebuild;

        void PushUndo()
        {
            if (root == null || batching) return;
            undo.Add(root.ToJsonString());
            if (undo.Count > 200) undo.RemoveAt(0);
            redo.Clear();
        }

        void Changed(bool rebuild = true)
        {
            Dirty = true;
            version++;
            if (!rebuild) return;
            if (batching) batchRebuild = true;
            else RequestRebuild(Program.SongTime);
        }

        void Undo()
        {
            if (undo.Count == 0) { Status("Nothing to undo"); return; }
            redo.Add(root!.ToJsonString());
            root = (JsonObject)JsonNode.Parse(undo[^1])!;
            undo.RemoveAt(undo.Count - 1);
            multiSelected.RemoveWhere(i => i < 0 || i >= Events.Count);
            selected = multiSelected.Contains(selected) ? selected : (multiSelected.Count > 0 ? multiSelected.Max() : -1);
            focusId = null;
            Changed();
            Status("Undo");
        }

        void Redo()
        {
            if (redo.Count == 0) { Status("Nothing to redo"); return; }
            undo.Add(root!.ToJsonString());
            root = (JsonObject)JsonNode.Parse(redo[^1])!;
            redo.RemoveAt(redo.Count - 1);
            multiSelected.RemoveWhere(i => i < 0 || i >= Events.Count);
            selected = multiSelected.Contains(selected) ? selected : (multiSelected.Count > 0 ? multiSelected.Max() : -1);
            focusId = null;
            Changed();
            Status("Redo");
        }

        void Status(string text) { status = text; statusTimer = 6f; }

        // =====================================================================
        //  Time helpers
        // =====================================================================
        double Snap => SnapOptions[snapIndex];

        static float EventTime(JsonObject? o, Chart chart)
        {
            if (o == null) return 0f;
            if (o["Bar"] != null) return chart.BarBeatToSeconds(GetInt(o, "Bar", 1), GetNum(o, "Beat", 1));
            return (float)GetNum(o, "TimeSeconds", 0);
        }

        (int bar, double beat) SnapTime(float t)
        {
            var chart = Program.CurrentChart;
            if (t <= 0) return (1, 1.0);
            var (bar, beat) = chart.SecondsToBarBeat(t + 0.0005f);
            double b0 = Math.Round((beat - 1) / Snap) * Snap;
            if (b0 >= chart.TimeSigNum - 1e-6) { bar++; b0 -= chart.TimeSigNum; }
            return (bar, Math.Round(b0 + 1, 4));
        }

        float BarBeatTime(int bar, double beat) => Program.CurrentChart.BarBeatToSeconds(bar, beat);

        void Seek(float t)
        {
            t = Math.Clamp(t, -Program.LeadInTime, Math.Max(0f, Program.LevelEndTime));
            RequestRebuild(t);
        }

        float StepSeconds(float at, double beats) => Program.CurrentChart.BeatsAfter(Math.Max(0f, at), beats);

        void RefreshEventTimes()
        {
            if (cachedVersion == version && eventTimes.Count == Events.Count) return;
            cachedVersion = version;
            eventTimes.Clear();
            var chart = Program.CurrentChart;
            for (int i = 0; i < Events.Count; i++) eventTimes.Add((i, EventTime(Events[i] as JsonObject, chart)));
            eventTimes.Sort((a, b) => a.time != b.time ? a.time.CompareTo(b.time) : a.index.CompareTo(b.index));
        }

        // =====================================================================
        //  JSON helpers
        // =====================================================================
        JsonObject? SelectedObject
        {
            get
            {
                if (root == null || selected < 0) return null;
                if (selected >= Events.Count) { selected = -1; return null; }
                return Events[selected] as JsonObject;
            }
        }
        JsonNode? SelectedNode => SelectedObject;

        static double GetNum(JsonObject o, string key, double fallback)
        {
            var n = o[key];
            if (n is not JsonValue v) return fallback;
            if (v.TryGetValue(out double d)) return d;
            if (v.TryGetValue(out int i)) return i;
            if (v.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            return fallback;
        }

        static int GetInt(JsonObject o, string key, int fallback) => (int)Math.Round(GetNum(o, key, fallback));
        static bool GetBool(JsonObject o, string key, bool fallback) => o[key] is JsonValue v && v.TryGetValue(out bool b) ? b : fallback;
        static string? GetStr(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue(out string? s) ? s : o[key]?.ToJsonString();

        static void SetNum(JsonObject o, string key, double value, bool integer)
        {
            if (integer) o[key] = (int)Math.Round(value);
            else o[key] = Math.Round(value, 4);
        }

        static string NewId(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..6];
        static string Type(JsonObject o) => GetStr(o, "EventType") ?? "?";

        // =====================================================================
        //  Creating objects
        // =====================================================================
        int Add(JsonObject ev)
        {
            if (!ev.ContainsKey("Diffs")) SetEventDiffs(ev, brushDiffs);
            laneVisible[EventLane(ev)] = true;
            Events.Add(ev);
            selected = Events.Count - 1;
            multiSelected.Clear();
            multiSelected.Add(selected);
            Changed();
            return selected;
        }

        void PlaceAtMouse(Vector2 mouse, bool shift)
        {
            float songTime = Program.SongTime;
            var (bar, beat) = SnapTime(Program.XToTime(mouse.X));
            float anchor = Program.StaffAnchorY(false);

            switch (tool)
            {
                case Tool.Sprite:
                    PushUndo();
                    if (brushStatic)
                    {
                        var (sb, sbeat) = SnapTime(songTime);
                        Add(new JsonObject
                        {
                            ["EventType"] = "SpawnDecoration", ["ID"] = NewId("dec"), ["TextureName"] = brushTexture,
                            ["Bar"] = sb, ["Beat"] = sbeat, ["IsStatic"] = true,
                            ["XOffset"] = MathF.Round(mouse.X - ScreenW / 2f), ["YOffset"] = MathF.Round(mouse.Y - anchor),
                            ["LeaveBar"] = sb + 2, ["LeaveBeat"] = sbeat, ["FadeInBeats"] = 0.5, ["FadeOutBeats"] = 0.5,
                            ["Scale"] = Math.Round(brushScale, 2), ["ColorHex"] = brushColor,
                            ["IsAdditive"] = brushAdditive,
                        });
                    }
                    else
                    {
                        Add(new JsonObject
                        {
                            ["EventType"] = "SpawnDecoration", ["ID"] = NewId("dec"), ["TextureName"] = brushTexture,
                            ["Bar"] = bar, ["Beat"] = beat, ["StaffStep"] = MouseStaffStep(mouse.Y),
                            ["Scale"] = Math.Round(brushScale, 2), ["ColorHex"] = brushColor,
                            ["IsAdditive"] = brushAdditive,
                        });
                    }
                    Status($"Placed sprite at bar {bar}, beat {beat:0.##}");
                    break;

                case Tool.Text:
                    {
                        PushUndo();
                        var (tb, tbeat) = SnapTime(songTime);
                        float x = MathF.Round(mouse.X - ScreenW / 2f);
                        if (Math.Abs(x) < 60) x = 0;   // snaps to the centre for lyrics
                        int i = Add(new JsonObject
                        {
                            ["EventType"] = "SpawnText", ["ID"] = NewId("txt"), ["IsStatic"] = true,
                            ["Bar"] = tb, ["Beat"] = tbeat, ["FadeInBeats"] = 0.5, ["LeaveBar"] = tb + 2, ["LeaveBeat"] = tbeat,
                            ["FadeOutBeats"] = 1, ["XOffset"] = x, ["YOffset"] = MathF.Round((mouse.Y - anchor) / 10f) * 10f,
                            ["Text"] = "New lyric", ["FontSize"] = 40, ["ColorHex"] = brushColor == "#FFFFFF" ? "#0024C4" : brushColor,
                            ["IsAdditive"] = brushAdditive,
                            ["OutlineThickness"] = 2, ["OutlineColorHex"] = "#000000", ["IsBold"] = true, ["IsUnderlined"] = false,
                        });
                        // Jump straight into typing the lyric
                        BeginEdit($"{i}.Text", "New lyric", v => { var o = Events[i] as JsonObject; if (o != null) { PushUndo(); o["Text"] = v.Replace("\\n", "\n"); Changed(); } });
                        focusBuffer = "";
                        Status("Type the lyric, then press Enter. Use \\n for a new line.");
                        break;
                    }

                case Tool.Colour:
                    PushUndo();
                    if (colorIsPulse)
                    {
                        if (shift)
                        {
                            int beats = Program.CurrentChart.TimeSigNum, added = 0;
                            multiSelected.Clear();
                            for (int b = 1; b <= beats; b++)
                            {
                                if (Events.OfType<JsonObject>().Any(o => Type(o) == "PulseColor" && GetInt(o, "Bar", -1) == bar &&
                                                                        Math.Abs(GetNum(o, "Beat", -1) - b) < 1e-4 && (GetStr(o, "Target") ?? "") == pulseTarget))
                                    continue;
                                var ev = MakePulse(bar, b);
                                SetEventDiffs(ev, brushDiffs);
                                Events.Add(ev);
                                selected = Events.Count - 1;
                                multiSelected.Add(selected);
                                added++;
                            }
                            if (added > 0) laneVisible[1] = true; // lane 2 for Tool.FX
                            Changed();
                            Status($"Filled bar {bar} with {added} pulses");
                        }
                        else
                        {
                            Add(MakePulse(bar, beat));
                            Status($"Pulse at bar {bar}, beat {beat:0.##}  (Shift+click fills the whole bar)");
                        }
                    }
                    else
                    {
                        Add(new JsonObject
                        {
                            ["Bar"] = bar, ["Beat"] = beat, ["EventType"] = "AnimateColor", ["Target"] = pulseTarget,
                            ["DurationBeats"] = colourDuration, ["ColorHex"] = pulseColor,
                            ["IsAdditive"] = pulseAdditive,
                        });
                        Status($"Colour change at bar {bar}, beat {beat:0.##}");
                    }
                    break;

                case Tool.FX:
                    {
                        PushUndo();
                        if (fxIsPulse)
                        {
                            if (shift)
                            {
                                int beats = Program.CurrentChart.TimeSigNum, added = 0;
                                multiSelected.Clear();
                                for (int b = 1; b <= beats; b++)
                                {
                                    if (Events.OfType<JsonObject>().Any(o => Type(o) == "PulseColor" && GetInt(o, "Bar", -1) == bar &&
                                                                            Math.Abs(GetNum(o, "Beat", -1) - b) < 1e-4 && (GetStr(o, "Target") ?? "") == pulseTarget))
                                        continue;
                                    var ev = MakePulse(bar, b);
                                    SetEventDiffs(ev, brushDiffs);
                                    Events.Add(ev);
                                    selected = Events.Count - 1;
                                    multiSelected.Add(selected);
                                    added++;
                                }
                                if (added > 0) laneVisible[2] = true; // lane 2 for Tool.FX
                                Changed();
                                Status($"Filled bar {bar} with {added} effect pulses");
                            }
                            else
                            {
                                Add(new JsonObject
                                {
                                    ["Bar"] = bar, ["Beat"] = beat, ["EventType"] = "PulseEffect", ["EffectName"] = fxName,
                                    ["Intensity"] = fxIntensity, ["Angle"] = fxAngle, ["FilterMode"] = fxFilterMode,
                                    ["FadeInBeats"] = pulseIn, ["HoldBeats"] = pulseHold, ["FadeOutBeats"] = pulseOut
                                });
                                Status($"Effect pulse at bar {bar}, beat {beat:0.##}");
                            }
                        }
                        else
                        {
                            Add(new JsonObject
                            {
                                ["Bar"] = bar, ["Beat"] = beat, ["EventType"] = "AnimateEffect", ["EffectName"] = fxName,
                                ["Intensity"] = fxIntensity, ["Angle"] = fxAngle, ["FilterMode"] = fxFilterMode, ["DurationBeats"] = colourDuration
                            });
                            Status($"Effect set at bar {bar}, beat {beat:0.##}");
                        }
                        break;
                    }

                case Tool.Stave:
                    {
                        PushUndo();
                        if (staveToolTarget == "Key Change")
                        {
                            Add(new JsonObject
                            {
                                ["Bar"] = bar, ["Beat"] = beat, ["EventType"] = "KeyChange",
                                ["KeySignature"] = Math.Clamp(brushKeySig, -7, 7),
                                ["IsMinor"] = brushKeyMinor
                            });
                            Status($"Key change -> {StaffMath.KeyName(brushKeySig, brushKeyMinor)} at bar {bar}, beat {beat:0.##}");
                        }
                        else if (staveToolTarget == "Spell Note")
                        {
                            var hit = Program.FindNearestSymbol(mouse);
                            var (sb, sbeat) = hit != null
                                ? Program.CurrentChart.SecondsToBarBeat(hit.TimeSeconds)
                                : (bar, beat);
                            sbeat = Math.Round(sbeat, 4);

                            var ev = new JsonObject
                            {
                                ["Bar"] = sb, ["Beat"] = sbeat, ["EventType"] = "SpellNote",
                                ["Accidental"] = brushAccidental
                            };
                            if (hit != null) ev["TargetPitch"] = hit.MidiPitch;
                            Add(ev);
                            Status(hit != null
                                ? $"Forced {brushAccidental} on note (MIDI {hit.MidiPitch}) at bar {sb}, beat {sbeat:0.##}"
                                : $"Forced {brushAccidental} at bar {sb}, beat {sbeat:0.##}");
                        }
                        else
                        {
                            float t = BarBeatTime(bar, beat);
                            var chart = Program.CurrentChart;
                            string eventType = staveToolTarget == "Backdrop" ? "ToggleStaveBackdrop"
                                             : staveToolTarget == "Low Guide" ? "ToggleLowNoteGuide"
                                             : staveToolTarget == "High Guide" ? "ToggleHighNoteGuide"
                                             : staveToolTarget == "Key Hints" ? "ToggleKeyHints"
                                             : staveToolTarget == "Beat Pulse" ? "ToggleBeatPulse"
                                             : "ToggleBassClef";
                            bool DefaultState() => staveToolTarget == "Beat Pulse" ? true
                                                 : staveToolTarget == "Low Guide" ? GetBool(root!, "InitialLowNoteGuide", false)
                                                 : staveToolTarget == "High Guide" ? GetBool(root!, "InitialHighNoteGuide", false)
                                                 : staveToolTarget == "Key Hints" ? GetBool(root!, "InitialKeyHints", true)
                                                 : staveToolTarget == "Bass Clef" ? GetBool(root!, "InitialBassClef", false) : false;
                            bool current = Events.OfType<JsonObject>()
                                                 .Where(o => Type(o) == eventType && EventTime(o, chart) < t && DiffsOverlap(o, brushDiffs))
                                                 .OrderBy(o => EventTime(o, chart)).Select(o => GetBool(o, "ToggleState", DefaultState()))
                                                 .DefaultIfEmpty(DefaultState()).Last();
                            var toggle = new JsonObject { ["Bar"] = bar, ["Beat"] = beat, ["EventType"] = eventType, ["ToggleState"] = !current };
                            if (eventType is "ToggleLowNoteGuide" or "ToggleHighNoteGuide")
                            {
                                // Effects are written out so the inspector shows exactly what will play (edit them there)
                                toggle["GuideShake"] = current ? 12.0 : 0.0;
                                toggle["GuideBurst"] = current;
                                toggle["GuideFlash"] = false;
                            }
                            Add(toggle);
                            Status($"{staveToolTarget} {(!current ? "on" : "off")} at bar {bar}, beat {beat:0.##}");
                        }
                        break;
                    }
                
                case Tool.Particles:
                    {
                        PushUndo();
                        var (pb, pbeat) = partStatic ? SnapTime(songTime) : (bar, beat);
                        float xOff = partSource == "Point"
                            ? (partStatic ? MathF.Round(mouse.X - ScreenW / 2f) : 0f)
                            : 0f;
                        float yOff = partSource == "Point" ? MathF.Round(mouse.Y - anchor) : 0f;

                        JsonObject MakeParticles(int b, double bt)
                        {
                            var obj = new JsonObject
                            {
                                ["Bar"] = b, ["Beat"] = bt, ["EventType"] = "SpawnParticles",
                                ["ParticleShape"] = partShape, ["ParticleSource"] = partSource,
                                ["ColorHex"] = partColor, ["ParticleOpacity"] = Math.Round(partOpacity, 2),
                                ["IsAdditive"] = partAdditive, ["ParticleCount"] = partCount,
                                ["Angle"] = Math.Round(partAngle, 1), ["ParticleSpread"] = Math.Round(partSpread, 1),
                                ["ParticleSpeed"] = Math.Round(partSpeed, 1), ["ParticleSize"] = Math.Round(partSize, 1),
                                ["ParticleLifetime"] = Math.Round(partLifetime, 2), ["ParticleGravity"] = Math.Round(partGravity, 1),
                                ["DurationBeats"] = partIsStream ? partDurationBeats : 0.0,
                                ["IsStatic"] = partStatic, ["XOffset"] = xOff, ["YOffset"] = yOff
                            };
                            if (partUseEndColor) obj["EndColorHex"] = partEndColor;
                            return obj;
                        }

                        if (!partIsStream && shift)
                        {
                            int beats = Program.CurrentChart.TimeSigNum;
                            for (int b = 1; b <= beats; b++) Add(MakeParticles(pb, b));
                            Status($"Filled bar {pb} with {beats} particle bursts");
                        }
                        else
                        {
                            Add(MakeParticles(pb, pbeat));
                            Status($"Placed {partShape} particles at bar {pb}, beat {pbeat:0.##}");
                        }
                        break;
                    }
                case Tool.Gradient:
                    {
                        PushUndo();
                        JsonObject MakeGradient(int b, double bt)
                        {
                            var obj = new JsonObject
                            {
                                ["Bar"] = b, ["Beat"] = bt, ["EventType"] = "SpawnGradient",
                                ["GradientStyle"] = gradStyle, ["GradientLayer"] = gradLayer,
                                ["ColorHex"] = gradColor, ["GradientOpacity"] = Math.Round(gradOpacity, 2),
                                ["GradientSize"] = Math.Round(gradSize, 2), ["GradientBeatPulse"] = Math.Round(gradBeatPulse, 2),
                                ["IsAdditive"] = gradAdditive
                            };
                            if (gradUseEndColor) obj["EndColorHex"] = gradEndColor;
                            if (gradIsPulse)
                            {
                                obj["FadeInBeats"] = pulseIn;
                                obj["HoldBeats"] = pulseHold;
                                obj["FadeOutBeats"] = pulseOut;
                            }
                            else
                            {
                                obj["LeaveBar"] = b + Math.Max(1, gradSpanBars);
                                obj["LeaveBeat"] = bt;
                                obj["FadeInBeats"] = 0.5;
                                obj["FadeOutBeats"] = 0.5;
                            }
                            return obj;
                        }

                        if (gradIsPulse && shift)
                        {
                            int beats = Program.CurrentChart.TimeSigNum;
                            for (int b = 1; b <= beats; b++) Add(MakeGradient(bar, b));
                            Status($"Filled bar {bar} with {beats} gradient pulses");
                        }
                        else
                        {
                            Add(MakeGradient(bar, beat));
                            Status($"Placed {gradStyle} gradient ({gradLayer}) at bar {bar}, beat {beat:0.##}");
                        }
                        break;
                    }
                case Tool.Rhythm:
                    {
                        PushUndo();
                        if (rhythmAction == "Manual")
                        {
                            Add(new JsonObject
                            {
                                ["Bar"] = bar, ["Beat"] = beat, ["EventType"] = "ManualPulse",
                                ["PulseStrength"] = Math.Round(rhythmStrength, 2)
                            });
                            Status($"Placed manual pulse at bar {bar}, beat {beat:0.##}");
                        }
                        else
                        {
                            var obj = new JsonObject
                            {
                                ["Bar"] = bar, ["Beat"] = beat, ["EventType"] = "SetRhythm",
                                ["RhythmMode"] = rhythmAction,
                                ["PulseStrength"] = Math.Round(rhythmStrength, 2)
                            };
                            if (rhythmAction == "Pattern") obj["RhythmPattern"] = rhythmPattern;
                            Add(obj);
                            Status(rhythmAction == "Pattern"
                                ? $"Set bar pulse pattern [{rhythmPattern}] at bar {bar}, beat {beat:0.##}"
                                : $"Set auto-pulse to {rhythmAction} at bar {bar}, beat {beat:0.##}");
                        }
                        break;
                    }
            }
        }

        JsonObject MakePulse(int bar, double beat) => new()
        {
            ["Bar"] = bar, ["Beat"] = beat, ["EventType"] = "PulseColor", ["Target"] = pulseTarget,
            ["FadeInBeats"] = pulseIn, ["HoldBeats"] = pulseHold, ["FadeOutBeats"] = pulseOut, ["ColorHex"] = pulseColor,
            ["IsAdditive"] = pulseAdditive,
        };

        static int MouseStaffStep(float y) => (int)MathF.Round((y - Program.StaffAnchorY(false)) / 16f);

        void ShiftEventByBeats(JsonObject o, int origBar, double origBeat, double? origLeaveBeats, double beatDelta)
        {
            var chart = Program.CurrentChart;
            int ts = Math.Max(1, chart.TimeSigNum);
            double totalBeats = Math.Max(0.0, (origBar - 1) * (double)ts + (origBeat - 1.0) + beatDelta);
            int newBar = (int)Math.Floor(totalBeats / ts) + 1;
            double rem = totalBeats - (newBar - 1) * ts;
            double newBeat = Math.Round(rem / Snap) * Snap;
            if (newBeat >= ts - 1e-6) { newBar++; newBeat -= ts; }
            newBeat = Math.Round(newBeat + 1.0, 4);

            if (origLeaveBeats.HasValue)
            {
                double leaveTotal = (newBar - 1) * (double)ts + (newBeat - 1.0) + Math.Max(0.0, origLeaveBeats.Value);
                int lb = (int)Math.Floor(leaveTotal / ts) + 1;
                double lbt = Math.Round(leaveTotal - (lb - 1) * ts + 1.0, 4);
                o["LeaveBar"] = lb; o["LeaveBeat"] = lbt;
            }
            o["Bar"] = newBar; o["Beat"] = newBeat;
            o.Remove("TimeSeconds");
        }

        static double? GetLeaveLengthBeats(JsonObject o, int bar, double beat)
        {
            if (o["LeaveBar"] == null) return null;
            int ts = Math.Max(1, Program.CurrentChart.TimeSigNum);
            double start = (bar - 1) * (double)ts + (beat - 1.0);
            double end = (GetInt(o, "LeaveBar", bar) - 1) * (double)ts + (GetNum(o, "LeaveBeat", beat) - 1.0);
            return Math.Max(0.0, end - start);
        }

        void DeleteSelected()
        {
            if (multiSelected.Count == 0) return;
            focusId = null; focusCommit = null; paletteFor = null; dragging = false;

            PushUndo();
            int count = multiSelected.Count;
            foreach (int idx in multiSelected.OrderByDescending(i => i))
                if (idx >= 0 && idx < Events.Count) Events.RemoveAt(idx);
            ClearSelection();
            Changed();
            Status(count == 1 ? "Deleted" : $"Deleted {count} events");
        }

        void DuplicateSelected(bool atPlayhead)
        {
            var objs = SelectedObjects;
            if (objs.Count == 0) return;
            PushUndo();
            AddClonedGroup(objs, atPlayhead);
            Status(objs.Count == 1 ? "Duplicated (one grid step later)" : $"Duplicated {objs.Count} events");
        }

        void Paste()
        {
            if (clipboard == null || clipboard.Count == 0) { Status("Nothing copied yet"); return; }
            PushUndo();
            AddClonedGroup(clipboard, true);
            Status(clipboard.Count == 1 ? "Pasted at the playhead" : $"Pasted {clipboard.Count} events at the playhead");
        }

        void AddClonedGroup(List<JsonObject> group, bool atPlayhead)
        {
            var chart = Program.CurrentChart;
            int ts = Math.Max(1, chart.TimeSigNum);
            double EarliestBeat(JsonObject o) => (GetInt(o, "Bar", 1) - 1) * (double)ts + (GetNum(o, "Beat", 1) - 1.0);

            double firstBeat = group.Min(EarliestBeat);
            double beatDelta = Snap;
            if (atPlayhead)
            {
                var (pb, pbt) = SnapTime(Program.SongTime);
                beatDelta = ((pb - 1) * (double)ts + (pbt - 1.0)) - firstBeat;
            }

            multiSelected.Clear();
            foreach (var src in group)
            {
                var copy = (JsonObject)src.DeepClone();
                if (Type(copy).StartsWith("Spawn")) copy["ID"] = NewId(Type(copy) == "SpawnText" ? "txt" : "dec");
                int bar = GetInt(copy, "Bar", 1);
                double beat = GetNum(copy, "Beat", 1);
                ShiftEventByBeats(copy, bar, beat, GetLeaveLengthBeats(copy, bar, beat), beatDelta);
                Events.Add(copy);
                selected = Events.Count - 1;
                multiSelected.Add(selected);
            }
            Changed();
        }


        List<JsonObject>? clipboard;

        // =====================================================================
        //  Frame
        // =====================================================================
        public void Draw()
        {
            if (!IsOpen) return;
            frame++;
            float dt = Raylib.GetFrameTime();
            statusTimer -= dt;

            if (root == null)
            {
                DrawPanelBackground();
                Ui.Text("Open a level from the map first.", PanelX + 20, 80, 24, Theme.TextDim, Ui.Body);
                return;
            }

            RefreshEventTimes();
            UpdatePicker(Raylib.GetMousePosition());
            HandleTextInput();
            if (focusId == null) HandleShortcuts();

            Vector2 mouse = Raylib.GetMousePosition();
            bool inPanel = mouse.X >= PanelX;

            DrawStrip(mouse, inPanel);
            HandlePlayfield(mouse, inPanel);
            DrawPanel(mouse);
            if (showHelp) DrawHelp();
        }

        // =====================================================================
        //  Keyboard
        // =====================================================================
        static bool Ctrl => Raylib.IsKeyDown(KeyboardKey.LeftControl) || Raylib.IsKeyDown(KeyboardKey.RightControl) ||
                            Raylib.IsKeyDown(KeyboardKey.LeftSuper)   || Raylib.IsKeyDown(KeyboardKey.RightSuper);
        static bool Shift => Raylib.IsKeyDown(KeyboardKey.LeftShift) || Raylib.IsKeyDown(KeyboardKey.RightShift);
        static bool Pressed(KeyboardKey k) => Raylib.IsKeyPressed(k) || Raylib.IsKeyPressedRepeat(k);

        void HandleShortcuts()
        {
            if (Ctrl)
            {
                if (Raylib.IsKeyPressed(KeyboardKey.S)) Save();
                if (Raylib.IsKeyPressed(KeyboardKey.Z)) { if (Shift) Redo(); else Undo(); }
                if (Raylib.IsKeyPressed(KeyboardKey.Y)) Redo();
                if (Raylib.IsKeyPressed(KeyboardKey.D)) DuplicateSelected(false);
                if (Raylib.IsKeyPressed(KeyboardKey.C) && multiSelected.Count > 0)
                {
                    clipboard = SelectedObjects.Select(o => (JsonObject)o.DeepClone()).ToList();
                    Status(clipboard.Count == 1 ? "Copied" : $"Copied {clipboard.Count} events");
                }
                if (Raylib.IsKeyPressed(KeyboardKey.V)) Paste();
                return;
            }

            if (Raylib.IsKeyPressed(KeyboardKey.Space)) { Paused = !Paused; Status(Paused ? "Paused" : "Playing"); }
            if (!Paused) return;   // while playing, the keyboard is the piano

            if (Raylib.IsKeyPressed(KeyboardKey.Delete) || Raylib.IsKeyPressed(KeyboardKey.Backspace)) DeleteSelected();
            if (Raylib.IsKeyPressed(KeyboardKey.Escape)) { ClearSelection(); showHelp = false; }
            if (Raylib.IsKeyPressed(KeyboardKey.E) && selected >= 0 && tool != Tool.Select) SelectEvent(selected);
            if (Raylib.IsKeyPressed(KeyboardKey.G)) { snapIndex = (snapIndex + 1) % SnapOptions.Length; Status("Snap: " + SnapLabels[snapIndex] + " beat"); }
            if (Raylib.IsKeyPressed(KeyboardKey.T)) SetTripletSnap(!tripletSnap);
            if (Raylib.IsKeyPressed(KeyboardKey.Home)) Seek(-Program.LeadInTime);
            if (Raylib.IsKeyPressed(KeyboardKey.H)) showHelp = !showHelp;

            KeyboardKey[] toolKeys = { KeyboardKey.One, KeyboardKey.Two, KeyboardKey.Three, KeyboardKey.Four, KeyboardKey.Five, KeyboardKey.Six, KeyboardKey.Seven, KeyboardKey.Eight, KeyboardKey.Nine };
            for (int i = 0; i < toolKeys.Length; i++) if (Raylib.IsKeyPressed(toolKeys[i])) SetTool((Tool)i);

            float now = Program.SongTime;
            double step = Shift ? Program.CurrentChart.TimeSigNum : Snap;
            if (Pressed(KeyboardKey.Right)) Seek(SnapToGrid(now + StepSeconds(now, step) + 0.001f));
            if (Pressed(KeyboardKey.Left)) Seek(SnapToGrid(now - StepSeconds(Math.Max(0, now - 0.5f), step) - 0.001f));

            if (multiSelected.Count > 0 && (Pressed(KeyboardKey.Up) || Pressed(KeyboardKey.Down)))
            {
                int dir = Pressed(KeyboardKey.Up) ? -1 : 1;
                PushUndo();
                foreach (var sel in SelectedObjects)
                {
                    if (sel["StaffStep"] != null) sel["StaffStep"] = GetInt(sel, "StaffStep", 0) + dir;
                    else SetNum(sel, "YOffset", GetNum(sel, "YOffset", 0) + dir * (Shift ? 50 : 10), false);
                }
                Changed();
            }
        }

        float SnapToGrid(float t)
        {
            if (t <= 0) return t;
            var (bar, beat) = SnapTime(t);
            return BarBeatTime(bar, beat);
        }

        // =====================================================================
        //  Timeline strip (beats, bars and a marker for every event)
        // =====================================================================
        void DrawStrip(Vector2 mouse, bool inPanel)
        {
            RefreshEventTimes();
            var chart = Program.CurrentChart;
            int right = PanelX;
            int lanesTop = StripTop + RulerHeight;
            var strip = new Rectangle(0, StripTop, right, StripHeight);

            Raylib.DrawRectangleRec(strip, new Color(10, 12, 22, 215));
            Raylib.DrawRectangle(0, StripTop, right, RulerHeight, new Color(16, 18, 30, 235));

            // Alternating lane backgrounds and horizontal dividers
            for (int l = 0; l < LaneCount; l++)
            {
                int ly = lanesTop + l * LaneHeight;
                if (l % 2 == 1)
                    Raylib.DrawRectangle(LaneHeaderW, ly, right - LaneHeaderW, LaneHeight, new Color(255, 255, 255, 7));
                Raylib.DrawLineEx(new Vector2(0, ly), new Vector2(right, ly), 1, new Color(255, 255, 255, 22));
            }
            Raylib.DrawLineEx(new Vector2(0, StripTop + StripHeight), new Vector2(right, StripTop + StripHeight), 2, Theme.Accent);

            // ---------------- Left-edge lane filter & solo toggles ----------------
            string? tooltipText = null;
            bool inStrip = !inPanel && mouse.Y >= StripTop && mouse.Y <= StripTop + StripHeight;

            // Top-left "All" reset button inside the ruler corner
            int visCount = laneVisible.Count(v => v);
            var allBtn = new Rectangle(0, StripTop, LaneHeaderW, RulerHeight);
            bool allHover = inStrip && Raylib.CheckCollisionPointRec(mouse, allBtn);
            bool anyHidden = visCount < LaneCount;
            Raylib.DrawRectangleRec(allBtn, anyHidden ? Theme.WithAlpha(Theme.Accent, allHover ? 0.55f : 0.32f)
                                                      : (allHover ? new Color(34, 38, 56, 240) : new Color(16, 18, 30, 245)));
            Ui.TextCentered(anyHidden ? $"ALL ({visCount}/4)" : "LANES", LaneHeaderW / 2f, StripTop + 4, 14,
                            anyHidden ? Color.White : Theme.TextFaint, Ui.Body);
            if (allHover)
            {
                tooltipText = anyHidden ? "Click to show all 4 lanes" : "Click a lane to toggle  |  Right-click to solo";
                if (Raylib.IsMouseButtonPressed(MouseButton.Left))
                {
                    for (int i = 0; i < LaneCount; i++) laneVisible[i] = true;
                    Status("Showing all timeline lanes");
                }
            }

            // Individual lane toggle buttons
            for (int l = 0; l < LaneCount; l++)
            {
                int ly = lanesTop + l * LaneHeight;
                var btn = new Rectangle(0, ly, LaneHeaderW, LaneHeight);
                bool on = laneVisible[l];
                bool hover = inStrip && Raylib.CheckCollisionPointRec(mouse, btn);

                Color bg = on ? (hover ? new Color(34, 38, 56, 245) : new Color(20, 22, 36, 245))
                              : (hover ? new Color(22, 24, 34, 240) : new Color(11, 12, 20, 245));
                Raylib.DrawRectangleRec(btn, bg);
                Raylib.DrawRectangle(0, ly + 2, 4, LaneHeight - 4, on ? LaneColors[l] : new Color(60, 64, 82, 140));
                Ui.Text(LaneNames[l], 10, ly + 3, 15, on ? Theme.Text : Theme.TextFaint, Ui.Body);

                if (!on)
                    Raylib.DrawLineEx(new Vector2(8, ly + LaneHeight / 2f), new Vector2(LaneHeaderW - 8, ly + LaneHeight / 2f), 1.5f, new Color(120, 124, 150, 130));

                if (hover)
                {
                    tooltipText = $"{LaneNames[l]}: {(on ? "Visible" : "Hidden")}\nClick: toggle  |  Right-click / Shift+click: solo";
                    bool soloClick = Raylib.IsMouseButtonPressed(MouseButton.Right) || (Shift && Raylib.IsMouseButtonPressed(MouseButton.Left));
                    if (soloClick)
                    {
                        bool alreadySolo = on && visCount == 1;
                        for (int k = 0; k < LaneCount; k++) laneVisible[k] = alreadySolo || k == l;
                        Status(alreadySolo ? "Showing all timeline lanes" : $"Soloed {LaneNames[l]} lane");
                    }
                    else if (Raylib.IsMouseButtonPressed(MouseButton.Left))
                    {
                        laneVisible[l] = !laneVisible[l];
                        Status($"{LaneNames[l]} lane {(laneVisible[l] ? "shown" : "hidden")}");
                    }
                }
            }
            Raylib.DrawLineEx(new Vector2(LaneHeaderW, StripTop), new Vector2(LaneHeaderW, StripTop + StripHeight), 2, new Color(255, 255, 255, 45));

            // ---------------- Scissored timeline area (ticks, playhead, markers) ----------------
            Raylib.BeginScissorMode(LaneHeaderW, StripTop, right - LaneHeaderW, StripHeight);

            // Beat ticks
            int beatIndex = 0;
            foreach (float bt in chart.BeatTimes)
            {
                float x = Program.TimeToX(bt);
                bool barStart = beatIndex % chart.TimeSigNum == 0;
                if (x >= LaneHeaderW - 10 && x < right)
                {
                    Raylib.DrawLineEx(new Vector2(x, barStart ? StripTop : StripTop + 14),
                                      new Vector2(x, StripTop + StripHeight),
                                      barStart ? 1.5f : 1f,
                                      barStart ? new Color(255, 255, 255, 70) : new Color(255, 255, 255, 22));
                    if (barStart)
                        Ui.Text((beatIndex / chart.TimeSigNum + 1).ToString(), x + 4, StripTop + 3, 16, Theme.TextDim, Ui.Body);
                }
                beatIndex++;
            }

            // Snap subdivisions inside the top ruler
            int subdiv = (int)Math.Round(1 / Snap);
            if (subdiv > 1)
            {
                for (int i = 0; i + 1 < chart.BeatTimes.Count; i++)
                {
                    float x0 = Program.TimeToX(chart.BeatTimes[i]), x1 = Program.TimeToX(chart.BeatTimes[i + 1]);
                    if (x1 < LaneHeaderW || x0 > right || (x1 - x0) / subdiv < 9) continue;
                    for (int k = 1; k < subdiv; k++)
                    {
                        float sx = x0 + (x1 - x0) * k / subdiv;
                        if (sx >= LaneHeaderW && sx < right)
                            Raylib.DrawLineEx(new Vector2(sx, StripTop + 16), new Vector2(sx, lanesTop), 1, new Color(255, 255, 255, 36));
                    }
                }
            }

            // Playhead line
            float px = Program.HitZoneX;
            Raylib.DrawLineEx(new Vector2(px, StripTop), new Vector2(px, StripTop + StripHeight), 2.5f, Theme.Accent);

            // Group visible markers per lane into clusters (events within 10px horizontally in the same lane)
            var laneClusters = new List<(float x, List<int> indices)>[LaneCount];
            for (int l = 0; l < LaneCount; l++) laneClusters[l] = new();

            foreach (var (index, time) in eventTimes)
            {
                float x = Program.TimeToX(time);
                if (x < LaneHeaderW - 20 || x > right + 20) continue;
                var o = Events[index] as JsonObject;
                if (o == null) continue;
                int lane = EventLane(o);
                if (!laneVisible[lane]) continue;

                var clusters = laneClusters[lane];
                if (clusters.Count > 0 && MathF.Abs(x - clusters[^1].x) <= 10f)
                    clusters[^1].indices.Add(index);
                else
                    clusters.Add((x, new List<int> { index }));
            }

            // Detect hovered cluster
            List<int>? hoverCluster = null;
            bool inTimeline = inStrip && mouse.X >= LaneHeaderW;
            if (inTimeline && mouse.Y >= lanesTop)
            {
                int mLane = Math.Clamp((int)((mouse.Y - lanesTop) / LaneHeight), 0, LaneCount - 1);
                float laneCy = lanesTop + mLane * LaneHeight + LaneHeight / 2f;
                float bestDist = 12f;
                foreach (var (cx, indices) in laneClusters[mLane])
                {
                    float d = Vector2.Distance(mouse, new Vector2(cx, laneCy));
                    if (d < bestDist) { bestDist = d; hoverCluster = indices; }
                }
            }

            // Draw markers per lane (staggered if stacked, selected event always on top)
            for (int l = 0; l < LaneCount; l++)
            {
                float laneCy = lanesTop + l * LaneHeight + LaneHeight / 2f;
                foreach (var (cx, indices) in laneClusters[l])
                {
                    bool isHoverCluster = ReferenceEquals(indices, hoverCluster);
                    bool containsSel = indices.Any(IsSelected);

                    var drawOrder = indices.Where(idx => !IsSelected(idx)).Concat(indices.Where(IsSelected)).ToList();

                    for (int m = 0; m < drawOrder.Count; m++)
                    {
                        int idx = drawOrder[m];
                        int visualDepth = Math.Min(drawOrder.Count - 1 - m, 2);
                        var pos = new Vector2(cx - visualDepth * 3.5f, laneCy - visualDepth * 1.5f);
                        bool isSel = IsSelected(idx);
                        bool isTop = m == drawOrder.Count - 1;
                        DrawMarker((JsonObject)Events[idx]!, pos, isSel ? 7.5f : 6f, isSel || (isTop && isHoverCluster));
                    }

                    // Small stack count badge when 2+ events share the same beat in this lane
                    if (indices.Count > 1)
                    {
                        var badge = new Vector2(cx + 9f, laneCy - 5.5f);
                        Raylib.DrawCircleV(badge, 6.5f, new Color(10, 12, 22, 240));
                        Raylib.DrawCircleLinesV(badge, 6.5f, isHoverCluster || containsSel ? Theme.Accent : Color.White);
                        Ui.TextCentered(indices.Count.ToString(), badge.X, badge.Y - 6.5f, 13, Color.White, Ui.Body);
                    }
                }
            }

            Raylib.EndScissorMode();

            // ---------------- Hover tooltip & timeline clicks ----------------
            if (hoverCluster != null)
            {
                if (hoverCluster.Count == 1)
                {
                    tooltipText = Describe((JsonObject)Events[hoverCluster[0]]!);
                }
                else
                {
                    var sb = new StringBuilder();
                    foreach (int idx in hoverCluster)
                        sb.Append(IsSelected(idx) ? "> " : "  ").AppendLine(Describe((JsonObject)Events[idx]!));
                    sb.Append("(click again or right-click to cycle)");
                    tooltipText = sb.ToString();
                }
            }

            if (tooltipText != null) Tooltip(mouse, tooltipText);

            // Active marquee box-select across the timeline lanes
            if (marqueeActive)
            {
                float x0 = Math.Clamp(Math.Min(marqueeStart.X, mouse.X), LaneHeaderW, right);
                float x1 = Math.Clamp(Math.Max(marqueeStart.X, mouse.X), LaneHeaderW, right);
                float y0 = Math.Clamp(Math.Min(marqueeStart.Y, mouse.Y), lanesTop, StripTop + StripHeight);
                float y1 = Math.Clamp(Math.Max(marqueeStart.Y, mouse.Y), lanesTop, StripTop + StripHeight);
                bool dragged = Vector2.Distance(marqueeStart, mouse) > 6f;

                if (Raylib.IsMouseButtonDown(MouseButton.Left))
                {
                    if (dragged)
                    {
                        var box = new Rectangle(x0, y0, x1 - x0, y1 - y0);
                        Raylib.DrawRectangleRec(box, Theme.WithAlpha(Theme.Accent, 0.22f));
                        Raylib.DrawRectangleLinesEx(box, 1.5f, Theme.Accent);
                    }
                }
                else
                {
                    marqueeActive = false;
                    if (dragged)
                    {
                        if (!marqueeAdditive) multiSelected.Clear();
                        for (int l = 0; l < LaneCount; l++)
                        {
                            float laneCy = lanesTop + l * LaneHeight + LaneHeight / 2f;
                            if (laneCy < y0 - 8f || laneCy > y1 + 8f) continue;
                            foreach (var (cx, indices) in laneClusters[l])
                                if (cx >= x0 - 6f && cx <= x1 + 6f)
                                    foreach (int idx in indices) multiSelected.Add(idx);
                        }
                        if (multiSelected.Count > 0)
                        {
                            tool = Tool.Select;
                            selected = multiSelected.Max();
                            paletteFor = null; propScroll = 0;
                            Status($"Selected {multiSelected.Count} events");
                        }
                        else ClearSelection();
                    }
                    else
                    {
                        var (bar, beat) = SnapTime(Program.XToTime(marqueeStart.X));
                        Seek(marqueeStart.X < Program.HitZoneX && Program.XToTime(marqueeStart.X) < 0 ? Program.XToTime(marqueeStart.X) : BarBeatTime(bar, beat));
                    }
                }
            }

            if (!inTimeline) return;

            if (hoverCluster != null && Raylib.IsMouseButtonPressed(MouseButton.Right) && hoverCluster.Count > 1)
            {
                int curIdx = hoverCluster.IndexOf(selected);
                SelectEvent(hoverCluster[(curIdx + 1) % hoverCluster.Count]);
                return;
            }

            if (Raylib.IsMouseButtonPressed(MouseButton.Left))
            {
                if (hoverCluster != null)
                {
                    if (Ctrl)
                    {
                        pendingCycleStack = null;
                        SelectEvent(hoverCluster[^1], toggle: true);
                    }
                    else if (hoverCluster.Count > 1 && hoverCluster.Any(IsSelected) && multiSelected.Count == 1)
                    {
                        pendingCycleStack = new List<int>(hoverCluster);
                        BeginDrag(mouse, true);
                    }
                    else
                    {
                        pendingCycleStack = null;
                        if (!hoverCluster.Any(IsSelected)) SelectEvent(hoverCluster[^1]);
                        BeginDrag(mouse, true);
                    }
                }
                else if (mouse.Y >= lanesTop)
                {
                    // Drag > 6px in the lanes = marquee box-select; short click = seek
                    marqueeActive = true;
                    marqueeAdditive = Ctrl || Shift;
                    marqueeStart = mouse;
                }
                else
                {
                    var (bar, beat) = SnapTime(Program.XToTime(mouse.X));
                    Seek(mouse.X < Program.HitZoneX && Program.XToTime(mouse.X) < 0 ? Program.XToTime(mouse.X) : BarBeatTime(bar, beat));
                }
            }

        }

        void DrawMarker(JsonObject o, Vector2 c, float r, bool highlight)
        {
            string type = Type(o);
            Color col = Program.ResolveColor(GetStr(o, "ColorHex"), Color.White);
            if (highlight) Raylib.DrawCircleV(c, r + 5, Theme.WithAlpha(Theme.Accent, 0.8f));
            switch (type)
            {
                case "PulseColor":
                    Raylib.DrawCircleV(c, r, col);
                    Raylib.DrawCircleLinesV(c, r, Color.White);
                    break;
                case "AnimateColor":
                    Raylib.DrawRectangleRec(new Rectangle(c.X - r, c.Y - r, r * 2, r * 2), col);
                    Raylib.DrawRectangleLinesEx(new Rectangle(c.X - r, c.Y - r, r * 2, r * 2), 1, Color.White);
                    break;
                case "SpawnText":
                    Raylib.DrawRectangleRounded(new Rectangle(c.X - r, c.Y - r, r * 2, r * 2), 0.3f, 4, new Color(255, 208, 64, 255));
                    Ui.TextCentered("T", c.X, c.Y - r + 1, r * 1.8f, Theme.Background, Ui.Body);
                    break;
                case "ToggleBassClef":
                case "ToggleStaveBackdrop":
                    Raylib.DrawRectangleRounded(new Rectangle(c.X - r, c.Y - r, r * 2, r * 2), 0.3f, 4, new Color(255, 100, 200, 255));
                    Ui.TextCentered("B", c.X, c.Y - r + 1, r * 1.8f, Theme.Background, Ui.Body);
                    break;
                case "ToggleBeatPulse":
                    Raylib.DrawCircleV(c, r, GetBool(o, "ToggleState", true) ? Theme.Good : Theme.TextFaint);
                    Raylib.DrawCircleLinesV(c, r, Color.White);
                    break;
                case "AnimateDecoration":
                    Raylib.DrawPoly(c, 3, r + 2, 90, new Color(255, 140, 0, 255));
                    break;
                case "AnimateEffect":
                case "PulseEffect":
                    Raylib.DrawPoly(c, 6, r + 1, 0, new Color(180, 110, 255, 255));
                    if (type == "PulseEffect") Raylib.DrawPolyLines(c, 6, r + 1, 0, Color.White);
                    break;
                case "SpawnParticles":
                    Raylib.DrawPoly(c, 4, r + 3, 0, col);
                    Raylib.DrawPoly(c, 4, r + 3, 45, col);
                    Raylib.DrawCircleV(c, r * 0.45f, Color.White);
                    break;
                case "SpawnGradient":
                    {
                        Color col2 = !string.IsNullOrWhiteSpace(GetStr(o, "EndColorHex"))
                            ? Program.ResolveColor(GetStr(o, "EndColorHex"), col)
                            : new Color((int)col.R, col.G, col.B, 40);
                        Raylib.DrawRectangleGradientV((int)(c.X - r), (int)(c.Y - r), (int)(r * 2), (int)(r * 2), col2, col);
                        Raylib.DrawRectangleLinesEx(new Rectangle(c.X - r, c.Y - r, r * 2, r * 2), 1.5f, Color.White);
                        break;
                    }
                case "SetRhythm":
                    {
                        string rm = GetStr(o, "RhythmMode") ?? "Default";
                        Color rCol = rm == "Off" ? Theme.TextFaint : rm == "Pattern" ? Theme.Perfect : Theme.Good;
                        Raylib.DrawPoly(c, 4, r + 2, 0, rCol);
                        Raylib.DrawPolyLinesEx(c, 4, r + 2, 0, 1.5f, Color.White);
                        break;
                    }
                case "ManualPulse":
                    Raylib.DrawCircleV(c, r, Theme.Accent);
                    Raylib.DrawCircleLinesV(c, r + 3, Color.White);
                    break;
                case "ToggleKeyHints":
                    Raylib.DrawCircleV(c, r, GetBool(o, "ToggleState", true) ? Theme.Gold : Theme.TextFaint);
                    Ui.TextCentered("#", c.X, c.Y - r + 1, r * 1.6f, Theme.Background, Ui.Body);
                    break;
                case "KeyChange":
                    Raylib.DrawRectangleRounded(new Rectangle(c.X - r, c.Y - r, r * 2, r * 2), 0.3f, 4, Theme.Gold);
                    Ui.TextCentered("K", c.X, c.Y - r + 1, r * 1.8f, Theme.Background, Ui.Body);
                    break;
                case "SpellNote":
                    Raylib.DrawCircleV(c, r, Theme.Perfect);
                    Ui.TextCentered(GetStr(o, "Accidental") == "Flat" ? "b" : GetStr(o, "Accidental") == "Natural" ? "n" : "#", c.X, c.Y - r + 1, r * 1.6f, Theme.Background, Ui.Body);
                    break;
                default:
                    Raylib.DrawPoly(c, 4, r + 2, 0, new Color(80, 210, 255, 255));
                    break;
            }
        }

        // =====================================================================
        //  Clicking and dragging on the stave
        // =====================================================================
        void HandlePlayfield(Vector2 mouse, bool inPanel)
        {
            bool inField = !inPanel && mouse.Y > StripTop + StripHeight;
            var level = Program.CurrentLevel;

            // Highlight the selected decoration
            foreach (var d in level.Decorations)
            {
                if (!IsSelected(d.SourceIndex) || !d.WasDrawn) continue;
                var b = d.LastBounds;
                var r = new Rectangle(b.X - 6, b.Y - 6, b.Width + 12, b.Height + 12);
                Raylib.DrawRectangleLinesEx(r, 3, Theme.Accent);
                foreach (var corner in new[] { new Vector2(r.X, r.Y), new Vector2(r.X + r.Width, r.Y), new Vector2(r.X, r.Y + r.Height), new Vector2(r.X + r.Width, r.Y + r.Height) })
                    Raylib.DrawRectangleV(corner - new Vector2(5, 5), new Vector2(10, 10), Color.White);
            }

            // Dragging in progress
            if (dragging)
            {
                if (Raylib.IsMouseButtonDown(MouseButton.Left)) UpdateDrag(mouse);
                else
                {
                    dragging = false;
                    if (pendingCycleStack != null && !dragUndoPushed && pendingCycleStack.Count > 1)
                    {
                        int curIdx = pendingCycleStack.IndexOf(selected);
                        SelectEvent(pendingCycleStack[(curIdx + 1) % pendingCycleStack.Count]);
                    }
                    else RequestRebuild(Program.SongTime);
                    pendingCycleStack = null;
                }
                return;
            }

            if (!inField || !Paused || showHelp) return;

            // Scrub with the mouse wheel
            float wheel = Raylib.GetMouseWheelMove();
            if (wheel != 0)
            {
                float now = Program.SongTime;
                double beats = (Shift ? Program.CurrentChart.TimeSigNum : Snap) * Math.Sign(wheel);
                float delta = StepSeconds(beats > 0 ? now : Math.Max(0, now - 0.5f), Math.Abs(beats)) * Math.Sign(wheel);
                Seek(SnapToGrid(now - delta));
            }

            // Guide line and ghost preview for the placement tools
            if (tool != Tool.Select)
            {
                bool usesPlayhead = tool == Tool.Text || (tool == Tool.Sprite && brushStatic);
                var (bar, beat) = SnapTime(usesPlayhead ? Program.SongTime : Program.XToTime(mouse.X));
                float gx = usesPlayhead ? Program.HitZoneX : Program.TimeToX(BarBeatTime(bar, beat));
                Raylib.DrawLineEx(new Vector2(gx, StripTop + StripHeight), new Vector2(gx, ScreenH - 130), 2, Theme.WithAlpha(Theme.Accent, 0.7f));

                if (tool == Tool.Sprite)
                {
                    var tex = Program.GetTexture(brushTexture);
                    float gy = brushStatic ? mouse.Y : Program.StaffAnchorY(false) + LevelLoader.StaffStepToYOffset(MouseStaffStep(mouse.Y));
                    float gxs = brushStatic ? mouse.X : gx;
                    Ui.TextureCentered(tex, gxs, gy, brushScale, Theme.WithAlpha(Program.ResolveColor(brushColor, Color.White), 0.55f));
                    Tooltip(mouse, brushStatic ? $"Static sprite from bar {bar} beat {beat:0.##}" : $"Bar {bar} | beat {beat:0.##} | step {MouseStaffStep(mouse.Y)}");
                }
                else if (tool == Tool.Particles && partSource == "Point")
                {
                    Vector2 origin = new( partStatic ? mouse.X : gx, mouse.Y );
                    Color pCol = Program.ResolveColor(partColor, Theme.Accent);
                    Raylib.DrawCircleLinesV(origin, 10, pCol);
                    float aRad = (float)partAngle * (MathF.PI / 180f);
                    float halfSpread = (float)partSpread * 0.5f * (MathF.PI / 180f);
                    Raylib.DrawLineEx(origin, origin + new Vector2(MathF.Cos(aRad), MathF.Sin(aRad)) * 55f, 2.5f, pCol);
                    Raylib.DrawLineEx(origin, origin + new Vector2(MathF.Cos(aRad - halfSpread), MathF.Sin(aRad - halfSpread)) * 42f, 1.5f, Theme.WithAlpha(pCol, 0.55f));
                    Raylib.DrawLineEx(origin, origin + new Vector2(MathF.Cos(aRad + halfSpread), MathF.Sin(aRad + halfSpread)) * 42f, 1.5f, Theme.WithAlpha(pCol, 0.55f));
                    Tooltip(mouse, $"Particles ({partShape}) at bar {bar} | beat {beat:0.##} (Shift: whole bar)");
                }
                else if (tool == Tool.Stave && staveToolTarget == "Spell Note")
                {
                    var hoverNote = Program.FindNearestSymbol(mouse);
                    if (hoverNote != null)
                    {
                        var np = Program.SymbolScreenPos(hoverNote);
                        Raylib.DrawRing(np, 20, 24, 0, 360, 28, Theme.Gold);
                        Tooltip(mouse, $"Force {brushAccidental} on MIDI {hoverNote.MidiPitch}");
                    }
                    else Tooltip(mouse, $"Force {brushAccidental} at bar {bar} | beat {beat:0.##} (hover a note to lock pitch)");
                }
                else Tooltip(mouse, tool switch
                {
                    Tool.Colour => colorIsPulse ? $"Pulse {pulseTarget} at bar {bar} | beat {beat:0.##}  (Shift: whole bar)" : $"Colour {pulseTarget} at bar {bar} | beat {beat:0.##}",
                    Tool.FX => $"Toggle {fxName} at bar {bar} | beat {beat:0.##}",
                    Tool.Stave => staveToolTarget == "Key Change" ? $"Key change -> {StaffMath.KeyName(brushKeySig, brushKeyMinor)} at bar {bar} | beat {beat:0.##}" : $"Toggle {staveToolTarget} at bar {bar} | beat {beat:0.##}",
                    Tool.Text => $"Lyric from bar {bar} | beat {beat:0.##}",
                    Tool.Gradient => $"{(gradIsPulse ? "Pulse" : "Span")} {gradStyle} gradient ({gradLayer}) at bar {bar} | beat {beat:0.##}",
                    Tool.Rhythm => rhythmAction == "Manual"
                      ? $"Manual pulse at bar {bar} | beat {beat:0.##}"
                      : $"Set rhythm ({rhythmAction}) at bar {bar} | beat {beat:0.##}",
                    _ => ""
                });

                if (Raylib.IsMouseButtonPressed(MouseButton.Left)) PlaceAtMouse(mouse, Shift);
                if (Raylib.IsMouseButtonPressed(MouseButton.Right)) SetTool(Tool.Select);   // keeps the last placed object selected
                return;
            }

            // Select tool: click a decoration to select it, drag to move it
            if (Raylib.IsMouseButtonPressed(MouseButton.Left))
            {
                var hit = level.Decorations.LastOrDefault(d => d.WasDrawn && Raylib.CheckCollisionPointRec(mouse, Grow(d.LastBounds, 6)));
                focusId = null;
                if (hit != null)
                {
                    if (Ctrl) SelectEvent(hit.SourceIndex, toggle: true);
                    else
                    {
                        if (!IsSelected(hit.SourceIndex)) SelectEvent(hit.SourceIndex);
                        BeginDrag(mouse, false);
                    }
                }
                else if (!Ctrl) ClearSelection();
            }
        }

        static Rectangle Grow(Rectangle r, float by) => new(r.X - by, r.Y - by, r.Width + by * 2, r.Height + by * 2);

        void BeginDrag(Vector2 mouse, bool marker)
        {
            if (multiSelected.Count == 0 || SelectedObject == null) return;
            dragging = true;
            dragIsMarker = marker;
            dragUndoPushed = false;
            dragStartMouse = mouse;
            dragStartTime = EventTime(SelectedObject, Program.CurrentChart);
            dragStarts.Clear();

            var chart = Program.CurrentChart;
            foreach (int idx in multiSelected)
            {
                if (idx < 0 || idx >= Events.Count || Events[idx] is not JsonObject o) continue;
                int bar = GetInt(o, "Bar", 1);
                double beat = GetNum(o, "Beat", 1);
                if (o["Bar"] == null) (bar, beat) = chart.SecondsToBarBeat(EventTime(o, chart));
                dragStarts[idx] = (bar, beat, GetLeaveLengthBeats(o, bar, beat), GetInt(o, "StaffStep", 0), (float)GetNum(o, "XOffset", 0), (float)GetNum(o, "YOffset", 0));
            }
        }

        void UpdateDrag(Vector2 mouse)
        {
            if (dragStarts.Count == 0) { dragging = false; return; }
            Vector2 delta = mouse - dragStartMouse;
            if (!dragUndoPushed && delta.Length() < 4) return;
            if (!dragUndoPushed) { PushUndo(); dragUndoPushed = true; }

            var chart = Program.CurrentChart;
            float startX = Program.TimeToX(dragStartTime);
            var (anchorBar, anchorBeat) = SnapTime(Program.XToTime(startX + delta.X));
            double anchorNewB = chart.BeatPosition(BarBeatTime(anchorBar, anchorBeat));
            double anchorOldB = chart.BeatPosition(dragStartTime);
            double beatDelta = Math.Round((anchorNewB - anchorOldB) / Snap) * Snap;

            bool moved = false;
            foreach (var (idx, st) in dragStarts)
            {
                if (idx < 0 || idx >= Events.Count || Events[idx] is not JsonObject o) continue;
                bool isStatic = GetBool(o, "IsStatic", false);

                if (isStatic && !dragIsMarker)
                {
                    SetNum(o, "XOffset", MathF.Round(st.x + delta.X), false);
                    SetNum(o, "YOffset", MathF.Round(st.y + delta.Y), false);
                    moved = true;
                }
                else
                {
                    int prevBar = GetInt(o, "Bar", -1);
                    double prevBeat = GetNum(o, "Beat", -1);
                    ShiftEventByBeats(o, st.bar, st.beat, st.leaveBeats, beatDelta);
                    if (GetInt(o, "Bar", -1) != prevBar || Math.Abs(GetNum(o, "Beat", -1) - prevBeat) > 1e-6)
                        moved = true;

                    if (!dragIsMarker)
                    {
                        if (o["StaffStep"] != null || Type(o) == "SpawnDecoration")
                        {
                            int step = st.step + (int)MathF.Round(delta.Y / 16f);
                            if (GetInt(o, "StaffStep", int.MinValue) != step) { o["StaffStep"] = step; moved = true; }
                        }
                        else
                        {
                            double y = Math.Round((st.y + delta.Y) / 5) * 5;
                            if (Math.Abs(GetNum(o, "YOffset", 0) - y) > 0.01) { SetNum(o, "YOffset", y, false); moved = true; }
                        }
                    }
                }
            }
            if (moved) Changed();
        }

        // =====================================================================
        //  Side panel
        // =====================================================================
        void DrawPanelBackground()
        {
            int x = PanelX;
            Raylib.DrawRectangle(x, 0, PanelWidth, ScreenH, new Color(18, 20, 32, 245));
            Raylib.DrawRectangle(x, 0, 4, ScreenH, Theme.Accent);
        }

        void DrawPanel(Vector2 mouse)
        {
            DrawPanelBackground();
            int x = PanelX + 20, w = PanelWidth - 40;
            int y = 14;

            Ui.Text("LEVEL EDITOR", x, y, 32, Theme.Text);
            Ui.TextRight(Dirty ? "unsaved" : "saved", x + w, y + 8, 20, Dirty ? Theme.Okay : Theme.Good, Ui.Body);
            y += 40;
            Ui.Text(Ui.Fit(Path.GetFileName(JsonPath), w, 18, Ui.Body), x, y, 18, Theme.TextFaint, Ui.Body);
            y += 28;

            int bw = (w - 18) / 4;
            if (SmallButton(new Rectangle(x, y, bw, 34), Paused ? "Play" : "Pause", !Paused)) Paused = !Paused;
            if (SmallButton(new Rectangle(x + (bw + 6), y, bw, 34), "Save", Dirty)) Save();
            if (SmallButton(new Rectangle(x + (bw + 6) * 2, y, bw, 34), "Undo", false, undo.Count > 0)) Undo();
            if (SmallButton(new Rectangle(x + (bw + 6) * 3, y, bw, 34), "Redo", false, redo.Count > 0)) Redo();
            y += 44;

            // Time readout
            float now = Program.SongTime;
            var (bar, beat) = now >= 0 ? Program.CurrentChart.SecondsToBarBeat(now) : (0, 0.0);
            string clock = now < 0 ? $"-{-now:0.00}s" : $"{(int)now / 60}:{now % 60:00.00}";
            Ui.Text(now < 0 ? "Count-in" : $"Bar {bar}   |   Beat {beat:0.00}", x, y, 26, Theme.Text, Ui.Body);
            Ui.TextRight(clock, x + w, y + 2, 22, Theme.TextDim, Ui.Body);
            y += 38;

            // Tools — Row 1: The original 6 tools
            string[] row1Names = { "Select", "Sprite", "Text", "Colour", "FX", "Stave" };
            int tw = (w - 5 * 5) / 6;
            for (int i = 0; i < row1Names.Length; i++)
                if (SmallButton(new Rectangle(x + i * (tw + 5), y, tw, 32), row1Names[i], tool == (Tool)i, true, 17)) SetTool((Tool)i);
            y += 37;

            // Tools — Row 2: Particles (7) & Gradient (8)
            int rw2 = (w - 12) / 3;
            if (SmallButton(new Rectangle(x, y, rw2, 32), "Particles (7)", tool == Tool.Particles, true, 17)) SetTool(Tool.Particles);
            if (SmallButton(new Rectangle(x + rw2 + 6, y, rw2, 32), "Gradient (8)", tool == Tool.Gradient, true, 17)) SetTool(Tool.Gradient);
            if (SmallButton(new Rectangle(x + (rw2 + 6) * 2, y, rw2, 32), "Rhythm (9)", tool == Tool.Rhythm, true, 17)) SetTool(Tool.Rhythm);
            y += 40;

            Ui.Text("Snap", x, y + 7, 20, Theme.TextDim, Ui.Body);
            for (int i = 0; i < SnapOptions.Length; i++)
                if (SmallButton(new Rectangle(x + 60 + i * 62, y, 56, 32), SnapLabels[i], snapIndex == i)) snapIndex = i;
            if (SmallButton(new Rectangle(x + 60 + 4 * 62, y, 82, 32), "Triplet", tripletSnap, true, 17)) SetTripletSnap(!tripletSnap);
            if (SmallButton(new Rectangle(x + w - 36, y, 36, 32), "?", showHelp)) showHelp = !showHelp;
            y += 42;

            Raylib.DrawRectangle(x, y, w, 2, new Color(255, 255, 255, 30));
            y += 10;

            // Middle section: properties of the selection, or brush options for the current tool
            var area = new Rectangle(PanelX, y, PanelWidth, ListTop - y - 10);
            Raylib.BeginScissorMode((int)area.X, (int)area.Y, (int)area.Width, (int)area.Height);
            float contentStart = y - propScroll;
            // Select tool: the selected object (or the level settings). Any other tool: always the brush for new
            // objects, so switching tabs never edits what you placed before.
            float end = tool != Tool.Select ? DrawBrush(x, contentStart, w, mouse, area)
                                : multiSelected.Count > 1 ? DrawMultiProperties(x, contentStart, w, mouse, area)
                                : SelectedObject != null ? DrawProperties(x, contentStart, w, mouse, area)
                                : DrawLevelProperties(x, contentStart, w, mouse, area);
            Raylib.EndScissorMode();
            float contentHeight = end - contentStart;
            float maxScroll = Math.Max(0, contentHeight - area.Height);
            if (Raylib.CheckCollisionPointRec(mouse, area) && !overNumber)
                propScroll -= Raylib.GetMouseWheelMove() * 40;
            propScroll = Math.Clamp(propScroll, 0, maxScroll);
            if (maxScroll > 0)
            {
                float barH = area.Height * area.Height / contentHeight;
                float barY = area.Y + (area.Height - barH) * (propScroll / maxScroll);
                Raylib.DrawRectangleRounded(new Rectangle(PanelX + PanelWidth - 8, barY, 4, barH), 1f, 4, new Color(255, 255, 255, 70));
            }
            overNumber = false;

            DrawEventList(x, w, mouse);

            // Status line
            Raylib.DrawRectangle(PanelX + 4, ScreenH - 44, PanelWidth - 4, 44, new Color(10, 12, 22, 255));
            string line = statusTimer > 0 ? status : "1-6 tools | G snap | T triplets | Space play | H help";
            Ui.Text(Ui.Fit(line, w, 19, Ui.Body), x, ScreenH - 32, 19, statusTimer > 0 ? Theme.Text : Theme.TextFaint, Ui.Body);
        }

        bool overNumber;

        float DrawBrush(int x, float y, int w, Vector2 mouse, Rectangle area)
        {
            // The object you just placed stays selected (so Delete and Cmd+D work on it), but the panel keeps showing
            // the brush. Edit (or E, or right-click on the stave) opens its full properties.
            if (SelectedObject is JsonObject last)
            {
                y += 6;
                var card = new Rectangle(x - 8, y - 8, w + 16, 0);
                float top = y - 8;
                Ui.Text("LAST PLACED", x, y, 18, Theme.TextFaint, Ui.Body);
                if (SmallButton(new Rectangle(x + w - 84, y - 4, 84, 28), "Delete", false, true, 16, area)) { DeleteSelected(); return y + 30; }
                if (SmallButton(new Rectangle(x + w - 174, y - 4, 84, 28), "Edit (E)", false, true, 16, area)) { SelectEvent(selected); return y + 30; }
                y += 26;
                string when = last["Bar"] != null ? $"{GetInt(last, "Bar", 1)}.{GetNum(last, "Beat", 1):0.##}  " : "";
                Ui.Text(Ui.Fit(when + Describe(last), w, 19, Ui.Body), x, y, 19, Theme.TextDim, Ui.Body);
                y += 28;
                // A new lyric is typed straight away, so its text box is shown here too
                if (Type(last) == "SpawnText" && Schema["SpawnText"].FirstOrDefault(f => f.Name == "Text") is Field tf)
                    y = FieldRow(last, tf, selected.ToString(CultureInfo.InvariantCulture), x, y, w, mouse, area);
                card.Height = y - top + 2;
                Raylib.DrawRectangleRoundedLinesEx(card, 0.12f, 6, 1, new Color(255, 255, 255, 40));
                y += 14;
            }

            Ui.Text(tool switch
            {
                Tool.Sprite => "NEW SPRITE", Tool.Text => "NEW LYRIC / TEXT",
                Tool.Colour => "NEW COLOUR / PULSE", Tool.FX => "NEW VISUAL EFFECT",
                Tool.Particles => "NEW PARTICLE EMITTER",
                Tool.Gradient => "NEW GRADIENT",
                Tool.Stave => "BASS CLEF / BACKDROP",
                Tool.Rhythm => "RHYTHM & PULSE",
                _ => ""
            }, x, y, 24, Theme.Accent);
            y += 34;

            if (tool is Tool.Stave or Tool.FX or Tool.Colour or Tool.Gradient or Tool.Particles or Tool.Rhythm)
            {
                y = DrawDiffSelector(x, y, w, brushDiffs, mouse, area);
                y += 4;
            }

            switch (tool)
            {
                case Tool.Sprite:
                    Hint(x, ref y, w, brushStatic ? "Click to place a sprite that stays on screen (from the playhead for 2 bars)."
                                                  : "Click on the stave to place a sprite that scrolls with the music.");
                    y = Row(x, y, w, "Stays on screen", () => BoolWidget(x + 200, y, "brush.static", brushStatic, v => brushStatic = v, mouse));
                    y = Row(x, y, w, "Scale", () => NumberWidget(x + 200, y, w - 200, "brush.scale", brushScale, 0.1, v => brushScale = (float)Math.Max(0.05, v), mouse, area));
                    y = Row(x, y, w, "Colour", () => ColorWidget(x + 200, y, w - 200, "brush.color", brushColor, v => brushColor = v, mouse, area));
                    if (paletteFor == "brush.color") y = ColourPicker(x, y, w, "brush.color", brushColor, v => brushColor = v, mouse, area);
                    y = Row(x, y, w, "Additive", () => BoolWidget(x + 200, y, "brush.additive", brushAdditive, v => brushAdditive = v, mouse));
                    y += 6;
                    Ui.Text("Texture", x, y, 20, Theme.TextDim, Ui.Body);
                    y += 26;
                    y = AssetGrid(x, y, w, brushTexture, v => brushTexture = v, mouse, area);
                    break;

                case Tool.Text:
                    Hint(x, ref y, w, "Scrub to where the lyric starts, then click where it should appear. Type it and press Enter.");
                    y = Row(x, y, w, "Colour", () => ColorWidget(x + 200, y, w - 200, "brush.color", brushColor, v => brushColor = v, mouse, area));
                    if (paletteFor == "brush.color") y = ColourPicker(x, y, w, "brush.color", brushColor, v => brushColor = v, mouse, area);
                    y = Row(x, y, w, "Additive", () => BoolWidget(x + 200, y, "brush.additive", brushAdditive, v => brushAdditive = v, mouse));
                    break;

                case Tool.Colour:
                    Hint(x, ref y, w, "Click a beat to change or pulse a colour. Shift+click pulses every beat of the bar.");
                    y = Row(x, y, w, "Mode", () => SegmentWidget(x + 140, y, w - 140, colorIsPulse ? "Pulse" : "Fade to new", new[] { "Fade to new", "Pulse" }, v => colorIsPulse = v == "Pulse", area));
                    y = Row(x, y, w, "Target", () => SegmentWidget(x + 140, y, w - 140, pulseTarget, new[] { "Background", "Stave", "Notes", "Floor" }, v => pulseTarget = v, area));
                    y = Row(x, y, w, "Colour", () => ColorWidget(x + 200, y, w - 200, "brush.pcolor", pulseColor, v => pulseColor = v, mouse, area));
                    if (paletteFor == "brush.pcolor") y = ColourPicker(x, y, w, "brush.pcolor", pulseColor, v => pulseColor = v, mouse, area);
                    else y = QuickPresets(x, y, w, v => pulseColor = v, mouse, area);
                    y = Row(x, y, w, "Additive", () => BoolWidget(x + 200, y, "brush.padditive", pulseAdditive, v => pulseAdditive = v, mouse));

                    if (colorIsPulse)
                    {
                        y = Row(x, y, w, "Fade in (beats)", () => NumberWidget(x + 200, y, w - 200, "brush.in", pulseIn, 0.1, v => pulseIn = Math.Max(0, v), mouse, area));
                        y = Row(x, y, w, "Hold (beats)", () => NumberWidget(x + 200, y, w - 200, "brush.hold", pulseHold, 0.25, v => pulseHold = Math.Max(0, v), mouse, area));
                        y = Row(x, y, w, "Fade out (beats)", () => NumberWidget(x + 200, y, w - 200, "brush.out", pulseOut, 0.1, v => pulseOut = Math.Max(0, v), mouse, area));
                    }
                    else
                    {
                        y = Row(x, y, w, "Duration (beats)", () => NumberWidget(x + 200, y, w - 200, "brush.dur", colourDuration, Snap, v => colourDuration = Math.Max(0, v), mouse, area));
                    }
                    break;

                case Tool.FX:
                    Hint(x, ref y, w, "Click a beat to set or pulse an effect. Intensity controls the strength, and Angle orbits the light origin.");
                    y = Row(x, y, w, "Mode", () => SegmentWidget(x + 140, y, w - 140, fxIsPulse ? "Pulse" : "Set", new[] { "Set", "Pulse" }, v => fxIsPulse = v == "Pulse", area));
                    Ui.Text("Effect", x, y + 6, 20, Theme.TextDim, Ui.Body);
                    y += 34;
                    y = ChipGrid(x, y, w, fxName, Effects, v => fxName = v, area);

                    double maxInt = fxName is "God Rays" or "Bloom" or "Radial Ripple" ? 2.0 : (fxName == "Motion Blur" ? 0.95 : 1.0);
                    fxIntensity = Math.Min(fxIntensity, maxInt);
                    y = Row(x, y, w, "Intensity", () => NumberWidget(x + 200, y, w - 200, "brush.fxint", fxIntensity, 0.05, v => fxIntensity = Math.Clamp(v, 0.0, maxInt), mouse, area));

                    if (fxName is "God Rays" or "Radial Ripple")
                        y = Row(x, y, w, "Angle (deg)", () => NumberWidget(x + 200, y, w - 200, "brush.fxang", fxAngle, 15, v => fxAngle = v, mouse, area));
                        
                    if (fxName == "Color Filter")
                        y = Row(x, y, w, "Filter", () => SegmentWidget(x + 140, y, w - 140, FilterModes[Math.Clamp(fxFilterMode, 0, FilterModes.Length - 1)], FilterModes, v => fxFilterMode = Array.IndexOf(FilterModes, v), area));

                    if (fxIsPulse)
                    {
                        y = Row(x, y, w, "Fade in (beats)", () => NumberWidget(x + 200, y, w - 200, "brush.fxin", pulseIn, 0.1, v => pulseIn = Math.Max(0, v), mouse, area));
                        y = Row(x, y, w, "Hold (beats)", () => NumberWidget(x + 200, y, w - 200, "brush.fxhold", pulseHold, 0.25, v => pulseHold = Math.Max(0, v), mouse, area));
                        y = Row(x, y, w, "Fade out (beats)", () => NumberWidget(x + 200, y, w - 200, "brush.fxout", pulseOut, 0.1, v => pulseOut = Math.Max(0, v), mouse, area));
                    }
                    else
                    {
                        y = Row(x, y, w, "Duration (beats)", () => NumberWidget(x + 200, y, w - 200, "brush.dur", colourDuration, Snap, v => colourDuration = Math.Max(0, v), mouse, area));
                    }
                    break;

                case Tool.Stave:
                    Hint(x, ref y, w, staveToolTarget switch
                    {
                        "Key Change" => "Click a beat to insert a manual key signature change.",
                        "Spell Note" => "Click directly on a note to force Sharp, Flat, or Natural (Natural on a black key leaves it unchanged).",
                        "Key Hints"  => "Click a beat to switch key signature hints on/off (a brief gold # or b before notes whose accidental comes from the key signature). On by default; the starting state is 'Key Sig Hints' in Level settings.",
                        _            => "Click a beat to switch the bass clef, backdrop, or low note guide on/off."
                    });
                    Ui.Text("Target", x, y + 6, 20, Theme.TextDim, Ui.Body);
                    y += 32;
                    y = ChipGrid(x, y, w, staveToolTarget, StaveTargets, v => staveToolTarget = v, area);

                    if (staveToolTarget == "Key Change")
                    {
                        y = Row(x, y, w, "Key (-7..+7)", () => NumberWidget(x + 200, y, w - 200, "stave.ks", brushKeySig, 1, v => brushKeySig = (int)Math.Clamp(v, -7, 7), mouse, area, true, true));
                        y = Row(x, y, w, "Minor key", () => BoolWidget(x + 200, y, "stave.min", brushKeyMinor, v => brushKeyMinor = v, mouse));
                        string sigTag = brushKeySig == 0 ? "0" : brushKeySig > 0 ? $"{brushKeySig}#" : $"{-brushKeySig}b";
                        Ui.Text($"Preview:  {StaffMath.KeyName(brushKeySig, brushKeyMinor)}  ({sigTag})", x, y + 2, 20, Theme.Gold, Ui.Body);
                        y += 32;
                    }
                    else if (staveToolTarget == "Spell Note")
                    {
                        y = Row(x, y, w, "Accidental", () => SegmentWidget(x + 140, y, w - 140, brushAccidental, AccidentalOpts, v => brushAccidental = v, area));
                    }
                    break;

                case Tool.Particles:
                    Hint(x, ref y, w, "Click a beat to spawn particles. Shift+click in Burst mode fills the bar.");
                    y = Row(x, y, w, "Mode", () => SegmentWidget(x + 140, y, w - 140, partIsStream ? "Stream" : "Burst", new[] { "Burst", "Stream" }, v => partIsStream = v == "Stream", area));
                    if (partIsStream)
                        y = Row(x, y, w, "Stream (beats)", () => NumberWidget(x + 200, y, w - 200, "part.dur", partDurationBeats, Snap, v => partDurationBeats = Math.Max(0.1, v), mouse, area));

                    Ui.Text("Shape", x, y + 6, 20, Theme.TextDim, Ui.Body);
                    y += 32;
                    y = ParticleShapeGrid(x, y, w, partShape, v => partShape = v, partColor, mouse, area);

                    Ui.Text("Source Position", x, y + 6, 20, Theme.TextDim, Ui.Body);
                    y += 32;
                    y = ChipGrid(x, y, w, partSource, ParticleSources, v => partSource = v, area);

                    if (partSource == "Point")
                        y = Row(x, y, w, "Screen space", () => BoolWidget(x + 200, y, "part.static", partStatic, v => partStatic = v, mouse));

                    y = Row(x, y, w, "Start colour", () => ColorWidget(x + 200, y, w - 200, "part.col", partColor, v => partColor = v, mouse, area));
                    if (paletteFor == "part.col") y = ColourPicker(x, y, w, "part.col", partColor, v => partColor = v, mouse, area);

                    y = Row(x, y, w, "Fade to 2nd col", () => BoolWidget(x + 200, y, "part.useend", partUseEndColor, v => partUseEndColor = v, mouse));
                    if (partUseEndColor)
                    {
                        y = Row(x, y, w, "End colour", () => ColorWidget(x + 200, y, w - 200, "part.ecol", partEndColor, v => partEndColor = v, mouse, area));
                        if (paletteFor == "part.ecol") y = ColourPicker(x, y, w, "part.ecol", partEndColor, v => partEndColor = v, mouse, area);
                    }

                    y = Row(x, y, w, "Opacity", () => NumberWidget(x + 200, y, w - 200, "part.op", partOpacity, 0.05, v => partOpacity = Math.Clamp(v, 0.05, 1.0), mouse, area));
                    y = Row(x, y, w, "Additive glow", () => BoolWidget(x + 200, y, "part.add", partAdditive, v => partAdditive = v, mouse));
                    y = Row(x, y, w, "Count", () => NumberWidget(x + 200, y, w - 200, "part.cnt", partCount, 4, v => partCount = (int)Math.Clamp(v, 1, 400), mouse, area, true, true));
                    y = Row(x, y, w, "Direction (deg)", () => NumberWidget(x + 200, y, w - 200, "part.ang", partAngle, 15, v => partAngle = v, mouse, area));
                    y = Row(x, y, w, "Spread (deg)", () => NumberWidget(x + 200, y, w - 200, "part.spr", partSpread, 15, v => partSpread = Math.Clamp(v, 0, 360), mouse, area));
                    y = Row(x, y, w, "Speed (px/s)", () => NumberWidget(x + 200, y, w - 200, "part.spd", partSpeed, 20, v => partSpeed = Math.Max(0, v), mouse, area));
                    y = Row(x, y, w, "Size (px)", () => NumberWidget(x + 200, y, w - 200, "part.sz", partSize, 1, v => partSize = Math.Clamp(v, 1, 120), mouse, area));
                    y = Row(x, y, w, "Lifetime (s)", () => NumberWidget(x + 200, y, w - 200, "part.life", partLifetime, 0.1, v => partLifetime = Math.Clamp(v, 0.1, 10.0), mouse, area));
                    y = Row(x, y, w, "Gravity", () => NumberWidget(x + 200, y, w - 200, "part.grav", partGravity, 50, v => partGravity = v, mouse, area));
                    break;
                
                case Tool.Gradient:
                    Hint(x, ref y, w, "Click a beat to add a layered gradient. Use 'Floor Glow' + 'Behind Stave' for glow rising behind the floor.");
                    y = Row(x, y, w, "Mode", () => SegmentWidget(x + 140, y, w - 140, gradIsPulse ? "Pulse" : "Span", new[] { "Span", "Pulse" }, v => gradIsPulse = v == "Pulse", area));
                    if (!gradIsPulse)
                        y = Row(x, y, w, "Length (bars)", () => NumberWidget(x + 200, y, w - 200, "grad.bars", gradSpanBars, 1, v => gradSpanBars = (int)Math.Clamp(v, 1, 128), mouse, area, true, true));

                    y = Row(x, y, w, "Layer", () => SegmentWidget(x + 140, y, w - 140, gradLayer, GradientLayers, v => gradLayer = v, area));
                    Ui.Text("Style / Position", x, y + 6, 20, Theme.TextDim, Ui.Body);
                    y += 32;
                    y = ChipGrid(x, y, w, gradStyle, GradientStyles, v => gradStyle = v, area);

                    y = Row(x, y, w, "Colour 1", () => ColorWidget(x + 200, y, w - 200, "grad.col", gradColor, v => gradColor = v, mouse, area));
                    if (paletteFor == "grad.col") y = ColourPicker(x, y, w, "grad.col", gradColor, v => gradColor = v, mouse, area);

                    y = Row(x, y, w, "Use 2nd colour", () => BoolWidget(x + 200, y, "grad.use2", gradUseEndColor, v => gradUseEndColor = v, mouse));
                    if (gradUseEndColor)
                    {
                        y = Row(x, y, w, "Colour 2", () => ColorWidget(x + 200, y, w - 200, "grad.col2", gradEndColor, v => gradEndColor = v, mouse, area));
                        if (paletteFor == "grad.col2") y = ColourPicker(x, y, w, "grad.col2", gradEndColor, v => gradEndColor = v, mouse, area);
                    }

                    y = Row(x, y, w, "Opacity", () => NumberWidget(x + 200, y, w - 200, "grad.op", gradOpacity, 0.05, v => gradOpacity = Math.Clamp(v, 0.05, 1.0), mouse, area));
                    y = Row(x, y, w, "Size (0-1)", () => NumberWidget(x + 200, y, w - 200, "grad.sz", gradSize, 0.05, v => gradSize = Math.Clamp(v, 0.05, 1.0), mouse, area));
                    y = Row(x, y, w, "Beat pulse", () => NumberWidget(x + 200, y, w - 200, "grad.bp", gradBeatPulse, 0.1, v => gradBeatPulse = Math.Clamp(v, 0.0, 1.0), mouse, area));
                    y = Row(x, y, w, "Additive glow", () => BoolWidget(x + 200, y, "grad.add", gradAdditive, v => gradAdditive = v, mouse));

                    if (gradIsPulse)
                    {
                        y = Row(x, y, w, "Fade in (beats)", () => NumberWidget(x + 200, y, w - 200, "grad.in", pulseIn, 0.1, v => pulseIn = Math.Max(0, v), mouse, area));
                        y = Row(x, y, w, "Hold (beats)", () => NumberWidget(x + 200, y, w - 200, "grad.hold", pulseHold, 0.25, v => pulseHold = Math.Max(0, v), mouse, area));
                        y = Row(x, y, w, "Fade out (beats)", () => NumberWidget(x + 200, y, w - 200, "grad.out", pulseOut, 0.1, v => pulseOut = Math.Max(0, v), mouse, area));
                    }
                    break;
                case Tool.Rhythm:
                    Hint(x, ref y, w, "Control how clefs, sprites, and gradients pulse across sections, or stamp one-off manual pulses.");
                    y = Row(x, y, w, "Action", () => SegmentWidget(x + 120, y, w - 120, rhythmAction, new[] { "Pattern", "Off", "Default", "Manual" }, v => rhythmAction = v, area));

                    if (rhythmAction == "Pattern")
                    {
                        y = Row(x, y, w, "Bar beats", () => TextWidget(x + 150, y, w - 150, "rhy.pat", rhythmPattern, v => rhythmPattern = v, mouse, area));

                        Ui.Text("Quick Presets", x, y + 6, 20, Theme.TextDim, Ui.Body);
                        y += 32;
                        int cols = 2;
                        float cw = (w - 6f) / cols;
                        for (int i = 0; i < RhythmPresets.Length; i++)
                        {
                            int colIdx = i % cols, rowIdx = i / cols;
                            var r = new Rectangle(x + colIdx * (cw + 6f), y + rowIdx * 36f, cw, 30);
                            bool active = string.Equals(rhythmPattern.Trim(), RhythmPresets[i].pattern, StringComparison.OrdinalIgnoreCase);
                            if (SmallButton(r, $"{RhythmPresets[i].label} ({RhythmPresets[i].pattern})", active, true, 15))
                                rhythmPattern = RhythmPresets[i].pattern;
                        }
                        y += ((RhythmPresets.Length + cols - 1) / cols) * 36f + 6f;
                    }
                    else if (rhythmAction == "Off")
                    {
                        Hint(x, ref y, w, "Stops all automatic beat pulses from this beat onward (Manual pulses still fire).");
                    }
                    else if (rhythmAction == "Default")
                    {
                        Hint(x, ref y, w, "Restores standard 1-pulse-per-beat behaviour from this beat onward.");
                    }
                    else if (rhythmAction == "Manual")
                    {
                        Hint(x, ref y, w, "Fires a single immediate pulse right on this beat, regardless of grid or Off state.");
                    }

                    if (rhythmAction != "Off")
                        y = Row(x, y, w, "Strength", () => NumberWidget(x + 200, y, w - 200, "rhy.str", rhythmStrength, 0.1, v => rhythmStrength = Math.Clamp(v, 0.1, 2.5), mouse, area));
                    break;
            }
            return y;
        }

        float DrawLevelProperties(int x, float y, int w, Vector2 mouse, Rectangle area)
        {
            Ui.Text("LEVEL SETTINGS", x, y, 24, Theme.Accent);
            y += 34;
            Hint(x, ref y, w, "Click a marker in the strip above, an event in the list, or a sprite on the stave to edit it.");
            foreach (var f in LevelFields) y = FieldRow(root!, f, "level", x, y, w, mouse, area);
            return y;
        }

        float DrawProperties(int x, float y, int w, Vector2 mouse, Rectangle area)
        {
            var o = SelectedObject!;
            string type = Type(o);
            Ui.Text(FriendlyType(type).ToUpper(), x, y, 24, Theme.Accent);
            if (SmallButton(new Rectangle(x + w - 92, y - 2, 92, 30), "Delete", false, true, 17)) { DeleteSelected(); return y + 30; }
            if (SmallButton(new Rectangle(x + w - 192, y - 2, 94, 30), "Duplicate", false, true, 17)) { DuplicateSelected(false); return y + 30; }
            y += 38;

            string id = selected.ToString(CultureInfo.InvariantCulture);
            foreach (var f in TimingFields) y = FieldRow(o, f, id, x, y, w, mouse, area);

            var evDiffs = GetEventDiffs(o);
            y = DrawDiffSelector(x, y, w, evDiffs, mouse, area, () =>
            {
                PushUndo();
                SetEventDiffs(o, evDiffs);
                Changed();
            });

            if (Schema.TryGetValue(type, out var fields))
                foreach (var f in fields) y = FieldRow(o, f, id, x, y, w, mouse, area);

            // Anything else in the JSON that the schema doesn't know about
            var known = new HashSet<string>(TimingFields.Select(f => f.Name).Concat(fields?.Select(f => f.Name) ?? Array.Empty<string>())) { "EventType", "Diffs" };
            var extras = o.Select(p => p.Key).Where(k => !known.Contains(k)).ToList();
            if (extras.Count > 0)
            {
                y += 6;
                Ui.Text("Other fields", x, y, 20, Theme.TextFaint, Ui.Body);
                y += 28;
                foreach (var key in extras)
                {
                    string raw = o[key]?.ToJsonString() ?? "null";
                    float rowY = y;
                    Ui.Text(Ui.Fit(key, 180, 20, Ui.Body), x, y + 6, 20, Theme.TextDim, Ui.Body);
                    TextWidget(x + 200, y, w - 240, $"{id}.raw.{key}", raw, v =>
                    {
                        PushUndo();
                        try { o[key] = JsonNode.Parse(v); } catch { o[key] = v; }
                        Changed();
                    }, mouse, area);
                    if (SmallButton(new Rectangle(x + w - 32, rowY, 32, 32), "x", false, true, 18)) { PushUndo(); o.Remove(key); Changed(); break; }
                    y += 38;
                }
            }

            if (type == "SpawnDecoration")
            {
                y += 6;
                Ui.Text("Texture", x, y, 20, Theme.TextDim, Ui.Body);
                y += 26;
                y = AssetGrid(x, y, w, GetStr(o, "TextureName") ?? "arrow", v => { PushUndo(); o["TextureName"] = v; Changed(); }, mouse, area);
            }
            return y + 10;
        }

        static List<Field> GetCommonFields(List<JsonObject> objs)
        {
            var result = new List<Field>();
            if (objs.Count == 0) return result;

            static string SchemaKey(JsonObject o) => Type(o) == "SpawnArrow" ? "SpawnDecoration" : Type(o);

            if (!Schema.TryGetValue(SchemaKey(objs[0]), out var firstFields)) return result;

            foreach (var f in firstFields)
            {
                string[]? commonOpts = f.Options;
                bool matchAll = true;
                for (int i = 1; i < objs.Count; i++)
                {
                    if (!Schema.TryGetValue(SchemaKey(objs[i]), out var otherFields)) { matchAll = false; break; }
                    var other = otherFields.FirstOrDefault(x => x.Name == f.Name && x.Kind == f.Kind && (x.Options != null) == (f.Options != null));
                    if (other == null) { matchAll = false; break; }
                    if (commonOpts != null && other.Options != null)
                    {
                        commonOpts = commonOpts.Intersect(other.Options).ToArray();
                        if (commonOpts.Length == 0) { matchAll = false; break; }
                    }
                }
                if (matchAll) result.Add(commonOpts != f.Options ? f with { Options = commonOpts } : f);
            }
            return result;
        }

        float DrawMultiProperties(int x, float y, int w, Vector2 mouse, Rectangle area)
        {
            var objs = SelectedObjects;
            if (objs.Count < 2) return DrawProperties(x, y, w, mouse, area);

            Ui.Text($"{objs.Count} SELECTED", x, y, 24, Theme.Accent);
            if (SmallButton(new Rectangle(x + w - 92, y - 2, 92, 30), "Delete", false, true, 17, area)) { DeleteSelected(); return y + 30; }
            if (SmallButton(new Rectangle(x + w - 192, y - 2, 94, 30), "Duplicate", false, true, 17, area)) { DuplicateSelected(false); return y + 30; }
            y += 34;

            // Summary of selected event types
            var typeSummary = string.Join(", ", objs.GroupBy(o => FriendlyType(Type(o))).Select(g => $"{g.Count()}x {g.Key}"));
            Hint(x, ref y, w, typeSummary + ". Changes below apply to every selected event.");

            // Batch time shift (- / + by current snap, or 1 bar with Shift)
            y = Row(x, y, w, "Shift timing", () =>
            {
                int wx = x + 200, ww = w - 200;
                int bw = (ww - 8) / 2;
                double delta = Shift ? Program.CurrentChart.TimeSigNum : Snap;
                string label = Shift ? "bar" : $"{SnapLabels[snapIndex]} bt";
                if (SmallButton(new Rectangle(wx, y, bw, 32), $"- {label}", false, true, 17, area))
                {
                    PushUndo();
                    foreach (var o in objs)
                    {
                        int b = GetInt(o, "Bar", 1); double bt = GetNum(o, "Beat", 1);
                        ShiftEventByBeats(o, b, bt, GetLeaveLengthBeats(o, b, bt), -delta);
                    }
                    Changed();
                }
                if (SmallButton(new Rectangle(wx + bw + 8, y, bw, 32), $"+ {label}", false, true, 17, area))
                {
                    PushUndo();
                    foreach (var o in objs)
                    {
                        int b = GetInt(o, "Bar", 1); double bt = GetNum(o, "Beat", 1);
                        ShiftEventByBeats(o, b, bt, GetLeaveLengthBeats(o, b, bt), delta);
                    }
                    Changed();
                }
            });

            // Shared Difficulty filter selector
            var commonDiffs = GetEventDiffs(objs[0]);
            bool diffsMixed = objs.Skip(1).Any(o => !GetEventDiffs(o).SequenceEqual(commonDiffs));
            if (diffsMixed) commonDiffs = new[] { false, false, false, false };
            y = DrawDiffSelector(x, y, w, commonDiffs, mouse, area, () =>
            {
                PushUndo();
                foreach (var o in objs) SetEventDiffs(o, commonDiffs);
                Changed();
            });

            // Intersected Schema fields common to all selected event types
            var commonFields = GetCommonFields(objs);
            if (commonFields.Count == 0)
            {
                y += 6;
                Hint(x, ref y, w, "No other parameters in common between these event types.");
            }
            else
            {
                y += 4;
                Ui.Text("COMMON PARAMETERS", x, y, 18, Theme.TextFaint, Ui.Body);
                y += 26;
                foreach (var f in commonFields)
                    y = MultiFieldRow(objs, f, x, y, w, mouse, area);
            }

            // If every selected item is a sprite, also allow changing their texture together
            if (objs.All(o => Type(o) is "SpawnDecoration" or "SpawnArrow"))
            {
                y += 6;
                Ui.Text("Texture (all)", x, y, 20, Theme.TextDim, Ui.Body);
                y += 26;
                string firstTex = GetStr(objs[0], "TextureName") ?? "arrow";
                bool sameTex = objs.All(o => string.Equals(GetStr(o, "TextureName") ?? "arrow", firstTex, StringComparison.OrdinalIgnoreCase));
                y = AssetGrid(x, y, w, sameTex ? firstTex : "", v =>
                {
                    PushUndo();
                    foreach (var o in objs) o["TextureName"] = v;
                    Changed();
                }, mouse, area);
            }

            return y + 10;
        }

        float MultiFieldRow(List<JsonObject> objs, Field f, int x, float y, int w, Vector2 mouse, Rectangle area)
        {
            string id = "multi." + f.Name;
            bool anyPresent = objs.Any(o => o[f.Name] != null);

            string ValueKey(JsonObject o) => o[f.Name] == null ? "<none>" : f.Kind switch
            {
                Kind.Int or Kind.Num => GetNum(o, f.Name, 0).ToString("G12", CultureInfo.InvariantCulture),
                Kind.Bool => GetBool(o, f.Name, false).ToString(),
                _ => GetStr(o, f.Name) ?? ""
            };
            bool allSame = objs.Select(ValueKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
            bool uniform = allSame && anyPresent;

            string label = (f.Label ?? Pretty(f.Name)) + (!allSame ? " *" : "");
            Ui.Text(Ui.Fit(label, 185, 20, Ui.Body), x, y + 6, 20, uniform ? Theme.TextDim : (!allSame ? Theme.Okay : Theme.TextFaint), Ui.Body);

            int wx = x + 200, ww = w - 200;
            bool optional = f.Name is not ("TextureName" or "Text" or "Target");
            if (anyPresent && optional) ww -= 36;

            void ApplyAll(Action<JsonObject> apply)
            {
                PushUndo();
                foreach (var o in objs) apply(o);
                Changed();
            }

            float endY = y + 38;
            var first = objs[0];

            switch (f.Kind)
            {
                case Kind.Int when f.Options != null:
                    {
                        int idx = Math.Clamp(GetInt(first, f.Name, Convert.ToInt32(f.Default ?? 0, CultureInfo.InvariantCulture)), 0, f.Options.Length - 1);
                        SegmentWidget(wx, y, ww, uniform ? f.Options[idx] : "", f.Options, v => ApplyAll(o => o[f.Name] = Array.IndexOf(f.Options, v)), area);
                        break;
                    }
                case Kind.Int:
                case Kind.Num:
                    {
                        double fallback = f.Default is IConvertible c ? Convert.ToDouble(c, CultureInfo.InvariantCulture) : DefaultFor(first, f.Name);
                        double value = uniform ? GetNum(first, f.Name, fallback) : fallback;
                        double step = f.Name is "Beat" or "LeaveBeat" or "TargetBeat" ? Snap : f.Step;
                        NumberWidget(wx, y, ww, id, value, step, v => ApplyAll(o => SetNum(o, f.Name, v, f.Kind == Kind.Int)), mouse, area, uniform, f.Kind == Kind.Int);
                        break;
                    }
                case Kind.Bool:
                    {
                        bool val = uniform && GetBool(first, f.Name, f.Default is bool fd && fd);
                        BoolWidget(wx, y, id, val, v => ApplyAll(o => o[f.Name] = v), mouse, uniform);
                        break;
                    }
                case Kind.Color:
                    {
                        string hex = uniform ? GetStr(first, f.Name) ?? "#FFFFFF" : (GetStr(first, f.Name) ?? (string?)f.Default ?? "#FFFFFF");
                        ColorWidget(wx, y, ww, id, hex, v => ApplyAll(o => o[f.Name] = v), mouse, area, uniform);
                        break;
                    }
                case Kind.Enum:
                    {
                        string cur = uniform ? GetStr(first, f.Name) ?? "" : "";
                        if (f.Name == "ParticleShape")
                            endY = Math.Max(endY, ParticleShapeGrid((int)wx, y, (int)ww, cur, v => ApplyAll(o => o[f.Name] = v), GetStr(first, "ColorHex") ?? "#FFFFFF", mouse, area));
                        else if (f.Options!.Length <= 3) SegmentWidget(wx, y, ww, cur, f.Options, v => ApplyAll(o => o[f.Name] = v), area);
                        else endY = Math.Max(endY, ChipGrid(wx, y, ww, cur, f.Options, v => ApplyAll(o => o[f.Name] = v), area));
                        break;
                    }
                case Kind.Text:
                    TextWidget(wx, y, ww, id, uniform ? (GetStr(first, f.Name) ?? "").Replace("\n", "\\n") : "-",
                               v => ApplyAll(o => o[f.Name] = v.Replace("\\n", "\n")), mouse, area);
                    break;
                default:
                    TextWidget(wx, y, ww, id, uniform ? GetStr(first, f.Name) ?? "" : "-",
                               v => ApplyAll(o => { if (v.Length == 0 && optional) o.Remove(f.Name); else o[f.Name] = v; }), mouse, area);
                    break;
            }

            if (anyPresent && optional && SmallButton(new Rectangle(x + w - 32, y, 32, 32), "x", false, true, 18, area))
                ApplyAll(o => o.Remove(f.Name));

            y = endY;
            if (f.Kind == Kind.Color && paletteFor == id)
            {
                string pickHex = GetStr(first, f.Name) ?? (string?)f.Default ?? "#FFFFFF";
                y = ColourPicker(x, y, w, id, pickHex, v => ApplyAll(o => o[f.Name] = v), mouse, area);
            }
            return y;
        }

        static string FriendlyType(string type) => type switch
        {
            "SpawnDecoration" => "Sprite", "SpawnArrow" => "Sprite", "SpawnText" => "Text", "PulseColor" => "Pulse",
            "AnimateColor" => "Colour change", "AnimateDecoration" => "Animate sprite", 
            "ToggleBassClef" => "Bass clef", "ToggleStaveBackdrop" => "Backdrop",
            "ToggleLowNoteGuide" => "Low guide", "ToggleHighNoteGuide" => "High guide", "ToggleKeyHints" => "Key hints",
            "AnimateEffect" => "Effect", "PulseEffect" => "Effect pulse", "SpawnGradient" => "Gradient",
            "ToggleBeatPulse" => "Beat pulse", "SpawnParticles" => "Particles",
            "SetRhythm" => "Rhythm", "ManualPulse" => "Manual pulse", "KeyChange" => "Key change", "SpellNote" => "Note spelling", _ => type
        };

        // ---------------- Generic field row ----------------
        float FieldRow(JsonObject o, Field f, string idPrefix, int x, float y, int w, Vector2 mouse, Rectangle area)
        {
            string id = idPrefix + "." + f.Name;
            bool present = o[f.Name] != null;
            Ui.Text(Ui.Fit(f.Label ?? Pretty(f.Name), 185, 20, Ui.Body), x, y + 6, 20, present ? Theme.TextDim : Theme.TextFaint, Ui.Body);
            int wx = x + 200, ww = w - 200;
            bool optional = idPrefix != "level" && f.Name is not ("Bar" or "Beat" or "EventType" or "TextureName" or "Text" or "Target");
            if (present && optional) ww -= 36;

            void Set(Action apply) { PushUndo(); apply(); Changed(); }
            float endY = y + 38;

            switch (f.Kind)
            {
                case Kind.Int when f.Options != null:
                    {
                        // A number that is really a choice (e.g. the colour filter mode): one button per option
                        int idx = Math.Clamp(present ? GetInt(o, f.Name, 0) : Convert.ToInt32(f.Default ?? 0, CultureInfo.InvariantCulture), 0, f.Options.Length - 1);
                        SegmentWidget(wx, y, ww, f.Options[idx], f.Options, v => Set(() => o[f.Name] = Array.IndexOf(f.Options, v)), area);
                        break;
                    }
                case Kind.Int:
                case Kind.Num:
                    {
                        double fallback = f.Default is IConvertible c ? Convert.ToDouble(c, CultureInfo.InvariantCulture) : DefaultFor(o, f.Name);
                        double value = present ? GetNum(o, f.Name, fallback) : fallback;
                        // Beat fields step by the snap size, so +/- walks the (triplet) grid
                        double step = f.Name is "Beat" or "LeaveBeat" or "TargetBeat" ? Snap : f.Step;
                        NumberWidget(wx, y, ww, id, value, step, v => Set(() => SetNum(o, f.Name, v, f.Kind == Kind.Int)), mouse, area, present, f.Kind == Kind.Int);
                        break;
                    }
                case Kind.Bool:
                    BoolWidget(wx, y, id, present ? GetBool(o, f.Name, false) : (bool)(f.Default ?? false), v => Set(() => o[f.Name] = v), mouse, present);
                    break;
                case Kind.Color:
                    ColorWidget(wx, y, ww, id, present ? GetStr(o, f.Name) ?? "" : (string?)f.Default ?? "#FFFFFF", v => Set(() => o[f.Name] = v), mouse, area, present);
                    break;
                case Kind.Enum:
                    {
                        string cur = present ? GetStr(o, f.Name) ?? "" : (string?)f.Default ?? "";
                        // Short lists are a row of buttons, long ones (effects, targets) a grid of chips: one click, no cycling
                        if (f.Name == "ParticleShape")
                            endY = Math.Max(endY, ParticleShapeGrid((int)wx, y, (int)ww, cur, v => Set(() => o[f.Name] = v), GetStr(o, "ColorHex") ?? "#FFFFFF", mouse, area));
                        else if (f.Options!.Length <= 3) SegmentWidget(wx, y, ww, cur, f.Options, v => Set(() => o[f.Name] = v), area);
                        else endY = Math.Max(endY, ChipGrid(wx, y, ww, cur, f.Options, v => Set(() => o[f.Name] = v), area));
                        break;
                    }
                case Kind.Text:
                    TextWidget(wx, y, ww, id, (present ? GetStr(o, f.Name) ?? "" : "").Replace("\n", "\\n"), v => Set(() => o[f.Name] = v.Replace("\\n", "\n")), mouse, area);
                    break;
                default:
                    TextWidget(wx, y, ww, id, present ? GetStr(o, f.Name) ?? "" : "", v => Set(() => { if (v.Length == 0 && optional) o.Remove(f.Name); else o[f.Name] = v; }), mouse, area);
                    break;
            }

            if (present && optional && SmallButton(new Rectangle(x + w - 32, y, 32, 32), "x", false, true, 18))
                Set(() => o.Remove(f.Name));

            y = endY;
            if (f.Kind == Kind.Color && paletteFor == id)
                y = ColourPicker(x, y, w, id, present ? GetStr(o, f.Name) ?? "#FFFFFF" : (string?)f.Default ?? "#FFFFFF", v => Set(() => o[f.Name] = v), mouse, area);
            return y;
        }

        double DefaultFor(JsonObject o, string name) => name switch
        {
            "LeaveBar" => GetInt(o, "Bar", 1) + 2,
            "LeaveBeat" => GetNum(o, "Beat", 1),
            "TargetBar" => GetInt(o, "Bar", 1),
            "TargetBeat" => GetNum(o, "Beat", 1),
            "FadeInBeats" or "FadeOutBeats" => 0.5,
            "Scale" => 1,
            _ => 0
        };

        static string Pretty(string name)
        {
            var sb = new StringBuilder();
            foreach (char c in name.Replace("Hex", ""))
            {
                if (char.IsUpper(c) && sb.Length > 0) sb.Append(' ');
                sb.Append(sb.Length == 0 ? c : char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        static float Row(int x, float y, int w, string label, Action widget)
        {
            Ui.Text(label, x, y + 6, 20, Theme.TextDim, Ui.Body);
            widget();
            return y + 38;
        }

        static void Hint(int x, ref float y, int w, string text)
        {
            foreach (var line in Wrap(text, w, 19))
            {
                Ui.Text(line, x, y, 19, Theme.TextFaint, Ui.Body);
                y += 23;
            }
            y += 8;
        }

        static IEnumerable<string> Wrap(string text, float width, float size)
        {
            var line = "";
            foreach (var word in text.Split(' '))
            {
                string attempt = line.Length == 0 ? word : line + " " + word;
                if (Ui.Measure(attempt, size, Ui.Body).X > width && line.Length > 0) { yield return line; line = word; }
                else line = attempt;
            }
            if (line.Length > 0) yield return line;
        }

        // =====================================================================
        //  Widgets
        // =====================================================================
        bool Clickable(Rectangle r, Vector2 mouse, Rectangle? clip) =>
            Raylib.CheckCollisionPointRec(mouse, r) && (clip == null || Raylib.CheckCollisionPointRec(mouse, clip.Value)) && !dragging;

        bool SmallButton(Rectangle r, string label, bool active = false, bool enabled = true, float size = 19, Rectangle? clip = null)
        {
            Vector2 mouse = Raylib.GetMousePosition();
            bool hover = enabled && Clickable(r, mouse, clip);
            Color fill = active ? Theme.Accent : hover ? new Color(70, 40, 52, 255) : Theme.ButtonFill;
            Raylib.DrawRectangleRounded(r, 0.3f, 6, fill);
            Raylib.DrawRectangleRoundedLinesEx(r, 0.3f, 6, active || hover ? 2 : 1, enabled ? Theme.Accent : new Color(90, 60, 66, 255));
            string t = Ui.Fit(label, r.Width - 8, size, Ui.Body);
            var m = Ui.Measure(t, size, Ui.Body);
            Ui.Text(t, r.X + (r.Width - m.X) / 2, r.Y + (r.Height - m.Y) / 2, size, enabled ? Theme.Text : Theme.TextFaint, Ui.Body);
            return hover && Raylib.IsMouseButtonPressed(MouseButton.Left);
        }

        void BeginEdit(string id, string initial, Action<string> commit)
        {
            CommitFocus();
            focusId = id;
            focusFrame = frame;
            focusBuffer = initial;
            focusCommit = commit;
        }

        void CommitFocus()
        {
            if (focusId == null) return;
            var commit = focusCommit;
            string value = focusBuffer;
            focusId = null;
            focusCommit = null;
            commit?.Invoke(value);
        }

        void HandleTextInput()
        {
            if (focusId == null) return;
            int c;
            while ((c = Raylib.GetCharPressed()) != 0)
                if (c >= 32 && focusBuffer.Length < 1000) focusBuffer += char.ConvertFromUtf32(c);
            if (Pressed(KeyboardKey.Backspace) && focusBuffer.Length > 0)
                focusBuffer = Ctrl ? "" : focusBuffer[..^1];
            if (Ctrl && Raylib.IsKeyPressed(KeyboardKey.V))
            {
                string clip = (Raylib.GetClipboardText_() ?? "").Replace("\r", "").Replace("\n", "\\n");
                int room = Math.Max(0, 1000 - focusBuffer.Length);
                if (clip.Length > room) clip = clip[..room];
                focusBuffer += clip;
            }
            if (Raylib.IsKeyPressed(KeyboardKey.Enter) || Raylib.IsKeyPressed(KeyboardKey.KpEnter)) CommitFocus();
            else if (Raylib.IsKeyPressed(KeyboardKey.Escape)) { focusId = null; focusCommit = null; }
            else if (Raylib.IsKeyPressed(KeyboardKey.Tab)) CommitFocus();
        }

        void TextWidget(float x, float y, float w, string id, string value, Action<string> commit, Vector2 mouse, Rectangle? clip)
        {
            var r = new Rectangle(x, y, w, 32);
            bool focused = focusId == id;
            bool hover = Clickable(r, mouse, clip);
            Raylib.DrawRectangleRounded(r, 0.25f, 6, focused ? new Color(40, 42, 64, 255) : new Color(26, 28, 44, 255));
            Raylib.DrawRectangleRoundedLinesEx(r, 0.25f, 6, focused ? 2 : 1, focused ? Theme.Accent : hover ? Theme.AccentSoft : new Color(70, 74, 100, 255));
            string shown = focused ? focusBuffer : value;
            bool caret = focused && (int)(Raylib.GetTime() * 2) % 2 == 0;
            string fitted = focused ? FitEnd(shown, w - 18, 19) : Ui.Fit(shown, w - 14, 19, Ui.Body);
            Ui.Text(fitted + (caret ? "|" : ""), x + 7, y + 6, 19, Theme.Text, Ui.Body);

            if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left) && !focused) BeginEdit(id, value, commit);
            else if (focused && frame != focusFrame && Raylib.IsMouseButtonPressed(MouseButton.Left) && !hover) CommitFocus();
        }

        static string FitEnd(string text, float width, float size)
        {
            while (text.Length > 0 && Ui.Measure(text, size, Ui.Body).X > width) text = text[1..];
            return text;
        }

        void NumberWidget(float x, float y, float w, string id, double value, double step, Action<double> set, Vector2 mouse, Rectangle? clip, bool present = true, bool integer = false)
        {
            var minus = new Rectangle(x, y, 32, 32);
            var plus = new Rectangle(x + w - 32, y, 32, 32);
            double mult = Shift ? 10 : 1;
            if (SmallButton(minus, "-", false, true, 22, clip)) set(Math.Round(value - step * mult, 4));
            if (SmallButton(plus, "+", false, true, 22, clip)) set(Math.Round(value + step * mult, 4));

            var field = new Rectangle(x + 36, y, w - 72, 32);
            string text = present ? value.ToString(integer ? "0" : "0.###", CultureInfo.InvariantCulture) : "-";
            if (Clickable(field, mouse, clip))
            {
                overNumber = true;
                float wheel = Raylib.GetMouseWheelMove();
                if (wheel != 0 && focusId != id) set(Math.Round(value + Math.Sign(wheel) * step * mult, 4));
            }
            TextWidget(field.X, field.Y, field.Width, id, text, v =>
            {
                if (double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) set(d);
                else if (v.Trim().Length > 0) Status($"'{v}' is not a number");
            }, mouse, clip);
            if (focusId == id && focusBuffer == "-") focusBuffer = "";
        }

        void BoolWidget(float x, float y, string id, bool value, Action<bool> set, Vector2 mouse, bool present = true)
        {
            var r = new Rectangle(x, y + 3, 56, 26);
            bool hover = Clickable(r, mouse, null);
            Raylib.DrawRectangleRounded(r, 1f, 12, value ? Theme.Accent : new Color(50, 54, 78, 255));
            Raylib.DrawCircleV(new Vector2(value ? r.X + r.Width - 13 : r.X + 13, r.Y + 13), 10, present ? Color.White : Theme.TextFaint);
            if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left)) set(!value);
        }

        void ColorWidget(float x, float y, float w, string id, string hex, Action<string> set, Vector2 mouse, Rectangle? clip, bool present = true)
        {
            var sw = new Rectangle(x, y, 32, 32);
            Color c = Program.ResolveColor(hex, Color.White);
            DrawSwatch(sw, c, 0.25f);
            Raylib.DrawRectangleRoundedLinesEx(sw, 0.25f, 6, paletteFor == id ? 3 : 1, paletteFor == id ? Theme.Accent : Color.White);
            if (Clickable(sw, mouse, clip) && Raylib.IsMouseButtonPressed(MouseButton.Left)) paletteFor = paletteFor == id ? null : id;
            TextWidget(x + 40, y, w - 40, id + ".hex", present ? hex : "-", v =>
            {
                string trimmed = v.Trim();
                if (Program.TryNormalizeDynamicColor(trimmed, out string dyn)) { set(dyn); return; }
                string h = trimmed.ToUpperInvariant();
                if (!h.StartsWith("#")) h = "#" + h;
                if (System.Text.RegularExpressions.Regex.IsMatch(h, "^#[0-9A-F]{6}([0-9A-F]{2})?$")) set(h);
                else Status("Use #RRGGBB, #RRGGBBAA, Character 1, Character 2, or Light Background");
            }, mouse, clip);
        }

        // ---------------- Choice widgets ----------------
        /// <summary>One button per option, side by side (for 2-3 options).</summary>
        void SegmentWidget(float x, float y, float w, string value, string[] options, Action<string> set, Rectangle? clip)
        {
            float gap = 4, bw = (w - gap * (options.Length - 1)) / options.Length;
            float size = 17;
            while (size > 13 && options.Any(o => Ui.Measure(o, size, Ui.Body).X > bw - 10)) size--;
            for (int i = 0; i < options.Length; i++)
                if (SmallButton(new Rectangle(x + i * (bw + gap), y, bw, 32), options[i], options[i] == value, true, size, clip) && options[i] != value)
                    set(options[i]);
        }

        /// <summary>Every option as a chip, wrapping onto new rows. Returns the y below the last row.</summary>
        float ChipGrid(float x, float y, float w, string value, string[] options, Action<string> set, Rectangle? clip)
        {
            const float h = 32, gap = 6, size = 17;
            float cx = x, cy = y;
            foreach (var opt in options)
            {
                float cw = Math.Min(w, Ui.Measure(opt, size, Ui.Body).X + 26);
                if (cx > x && cx + cw > x + w) { cx = x; cy += h + gap; }
                if (SmallButton(new Rectangle(cx, cy, cw, h), opt, opt == value, true, size, clip) && opt != value) set(opt);
                cx += cw + gap;
            }
            return cy + h + gap + 2;
        }

        void EnumWidget(float x, float y, float w, string id, string value, string[] options, Action<string> set, Vector2 mouse, Rectangle? clip)
            => SegmentWidget(x, y, w, value, options, set, clip);

        // ---------------- Colour picker ----------------
        // Saturation/brightness square + hue bar, a hex box (in the row above) and user presets.
        // Presets are saved in editor_colours.json next to the game, so they're shared by every level.
        const string PresetFile = "editor_colours.json";
        List<string>? presets;
        float pickH, pickS = 1, pickV = 1;
        float pickA = 1;         // opacity, 0..1 (written as the AA byte of #RRGGBBAA; omitted when fully opaque)
        int pickDrag;            // 0 none, 1 square, 2 hue bar, 3 opacity bar
        string? pickDragId;
        Action<string>? pickDragSet;

        List<string> Presets
        {
            get
            {
                if (presets != null) return presets;
                presets = new List<string>(Palette);
                try
                {
                    if (File.Exists(PresetFile) && JsonNode.Parse(File.ReadAllText(PresetFile)) is JsonArray arr)
                    {
                        var loaded = arr.Select(n => n?.ToString() ?? "").Where(IsHex).Select(h => h.ToUpperInvariant()).ToList();
                        for (int i = 0; i < Math.Min(loaded.Count, presets.Count); i++) presets[i] = loaded[i];
                    }
                }
                catch { }
                return presets;
            }
        }

        void SavePresets()
        {
            try { File.WriteAllText(PresetFile, new JsonArray(Presets.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()).ToJsonString()); }
            catch (Exception ex) { Status("Could not save presets: " + ex.Message); }
        }

        static bool IsHex(string h) => System.Text.RegularExpressions.Regex.IsMatch(h, "^#[0-9A-Fa-f]{6}([0-9A-Fa-f]{2})?$");

        /// <summary>One row of the presets, shown under a colour row even when the picker is closed (one click to apply).</summary>
        float QuickPresets(int x, float y, int w, Action<string> set, Vector2 mouse, Rectangle area)
        {
            var list = Presets;
            int n = list.Count;
            float size = (w - (n - 1) * 4f) / n;
            for (int i = 0; i < n; i++)
            {
                var r = new Rectangle(x + i * (size + 4), y, size, 24);
                bool hover = Clickable(r, mouse, area);
                DrawSwatch(r, Ui.ParseHex(list[i], Color.White), 0.3f);
                Raylib.DrawRectangleRoundedLinesEx(r, 0.3f, 6, hover ? 3 : 1, hover ? Theme.Accent : new Color(255, 255, 255, 70));
                if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left)) set(list[i]);
            }
            return y + 34;
        }

        float ColourPicker(int x, float y, int w, string id, string hex, Action<string> set, Vector2 mouse, Rectangle area)
        {
            Color cur = Program.ResolveColor(hex, Color.White);
            if (pickDrag == 0 || pickDragId != id)
            {
                var (h, sat, val) = ToHsv(cur);
                if (sat > 0.001f && val > 0.001f) pickH = h;   // keep the hue when the colour is grey/black
                pickS = sat; pickV = val;
                pickA = cur.A / 255f;
            }

            float barW = 34, gap = 10, sqH = 170;
            var sq = new Rectangle(x, y, w - barW - gap, sqH);
            var bar = new Rectangle(x + w - barW, y, barW, sqH);
            var alphaBar = new Rectangle(x, y + sqH + 12 + 24, w, 22);

            // Square: white -> hue across, then transparent -> black down
            Color hueCol = FromHsv(pickH, 1, 1);
            Raylib.DrawRectangleGradientH((int)sq.X, (int)sq.Y, (int)sq.Width, (int)sq.Height, Color.White, hueCol);
            Raylib.DrawRectangleGradientV((int)sq.X, (int)sq.Y, (int)sq.Width, (int)sq.Height, new Color(0, 0, 0, 0), Color.Black);
            Raylib.DrawRectangleLinesEx(sq, 1, new Color(255, 255, 255, 80));
            // Hue bar: six gradient segments
            for (int k = 0; k < 6; k++)
            {
                float y0 = bar.Y + bar.Height * k / 6f, y1 = bar.Y + bar.Height * (k + 1) / 6f;
                Raylib.DrawRectangleGradientV((int)bar.X, (int)MathF.Round(y0), (int)bar.Width, (int)MathF.Ceiling(y1 - y0) + 1,
                                              FromHsv(k * 60f, 1, 1), FromHsv((k + 1) * 60f % 360f, 1, 1));
            }
            Raylib.DrawRectangleLinesEx(bar, 1, new Color(255, 255, 255, 80));

            var dot = new Vector2(sq.X + pickS * sq.Width, sq.Y + (1 - pickV) * sq.Height);
            Raylib.DrawCircleLinesV(dot, 8, Color.Black);
            Raylib.DrawCircleLinesV(dot, 7, Color.White);
            float hy = bar.Y + pickH / 360f * bar.Height;
            Raylib.DrawRectangleLinesEx(new Rectangle(bar.X - 3, hy - 4, bar.Width + 6, 8), 2, Color.White);

            // Start a drag (the drag itself is handled in UpdatePicker every frame, even if the mouse leaves the square)
            if (Raylib.IsMouseButtonPressed(MouseButton.Left) && pickDrag == 0)
            {
                int which = Clickable(sq, mouse, area) ? 1 : Clickable(bar, mouse, area) ? 2 : Clickable(alphaBar, mouse, area) ? 3 : 0;
                if (which != 0)
                {
                    if (!id.StartsWith("brush.")) PushUndo();   // the whole drag is one undo step (brushes have no undo)
                    batching = true;
                    pickDrag = which; pickDragId = id; pickDragSet = set;
                    pickRectSq = sq; pickRectBar = bar; pickRectAlpha = alphaBar;
                    UpdatePicker(mouse);
                }
            }
            if (pickDragId == id) { pickRectSq = sq; pickRectBar = bar; pickRectAlpha = alphaBar; pickDragSet = set; }
            y += sqH + 12;

            // Opacity: checkerboard behind a transparent -> opaque strip of the current colour
            int pct = (int)MathF.Round(pickA * 100f);
            Ui.Text("Opacity", x, y + 2, 18, Theme.TextDim, Ui.Body);
            Ui.TextRight(pct + "%", x + w, y + 2, 18, pct < 100 ? Color.White : Theme.TextDim, Ui.Body);
            Color rgb = FromHsv(pickH, pickS, pickV);
            DrawChecker(alphaBar, 7);
            Raylib.DrawRectangleGradientH((int)alphaBar.X, (int)alphaBar.Y, (int)alphaBar.Width, (int)alphaBar.Height,
                                          new Color(rgb.R, rgb.G, rgb.B, (byte)0), rgb);
            Raylib.DrawRectangleLinesEx(alphaBar, 1, new Color(255, 255, 255, 80));
            float ax = alphaBar.X + pickA * alphaBar.Width;
            Raylib.DrawRectangleLinesEx(new Rectangle(ax - 4, alphaBar.Y - 3, 8, alphaBar.Height + 6), 2, Color.White);
            Raylib.DrawRectangleLinesEx(new Rectangle(ax - 5, alphaBar.Y - 4, 10, alphaBar.Height + 8), 1, Color.Black);
            y += 24 + 22 + 12;

            // Dynamic colours: Character 1, Character 2, Background
            Ui.Text("Dynamic", x, y + 2, 18, Theme.TextDim, Ui.Body);
            y += 24;
            (string token, string label)[] dynColors =
            {
                ("Character 1",      "Char 1"),
                ("Character 2",      "Char 2"),
                ("Light Background", "Light BG")
            };
            float dw = (w - 12f) / 3f;
            for (int i = 0; i < dynColors.Length; i++)
            {
                var r = new Rectangle(x + i * (dw + 6f), y, dw, 30);
                bool active = string.Equals(hex, dynColors[i].token, StringComparison.OrdinalIgnoreCase);
                bool hover = Clickable(r, mouse, area);
                Color dc = Program.ResolveColor(dynColors[i].token, Color.White);

                Raylib.DrawRectangleRounded(r, 0.3f, 6, active ? Theme.WithAlpha(dc, 0.3f) : new Color(26, 28, 44, 255));
                Raylib.DrawRectangleRoundedLinesEx(r, 0.3f, 6, active || hover ? 2 : 1, active ? dc : hover ? Color.White : new Color(70, 74, 100, 255));
                Raylib.DrawCircleV(new Vector2(r.X + 14, r.Y + 15), 6, dc);
                Raylib.DrawCircleLines((int)(r.X + 14), (int)(r.Y + 15), 6, Color.White);
                Ui.Text(dynColors[i].label, r.X + 26, r.Y + 6, 17, active ? Color.White : Theme.TextDim, Ui.Body);

                if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left)) set(dynColors[i].token);
            }
            y += 38;

            // Presets: click to use, right-click or Shift+click to store the current colour in that slot
            Ui.Text("Presets", x, y + 2, 18, Theme.TextDim, Ui.Body);
            Ui.TextRight("right-click / Shift+click: save here", x + w, y + 3, 16, Theme.TextFaint, Ui.Body);
            y += 26;
            var list = Presets;
            int cols = 6;
            float size = (w - (cols - 1) * 6f) / cols;
            for (int i = 0; i < list.Count; i++)
            {
                var r = new Rectangle(x + (i % cols) * (size + 6), y + (i / cols) * 36, size, 30);
                bool hover = Clickable(r, mouse, area);
                DrawSwatch(r, Ui.ParseHex(list[i], Color.White), 0.3f);
                bool same = string.Equals(list[i], hex, StringComparison.OrdinalIgnoreCase);
                Raylib.DrawRectangleRoundedLinesEx(r, 0.3f, 6, hover || same ? 3 : 1, hover ? Theme.Accent : same ? Color.White : new Color(255, 255, 255, 70));
                if (!hover) continue;
                bool store = Raylib.IsMouseButtonPressed(MouseButton.Right) || (Shift && Raylib.IsMouseButtonPressed(MouseButton.Left));
                if (store)
                {
                    list[i] = (Program.IsDynamicColor(hex) ? ToHex(cur) : hex).ToUpperInvariant();
                    SavePresets();
                    Status($"Preset {i + 1} set to {list[i]}");
                }
                else if (Raylib.IsMouseButtonPressed(MouseButton.Left)) set(list[i]);
            }
            y += (list.Count + cols - 1) / cols * 36 + 4;
            if (SmallButton(new Rectangle(x, y, w, 30), "Done", false, true, 17, area)) paletteFor = null;
            return y + 42;
        }

        Rectangle pickRectSq, pickRectBar, pickRectAlpha;

        /// <summary>Applies an in-progress picker drag, and ends it when the mouse is released. Called every frame.</summary>
        void UpdatePicker(Vector2 mouse)
        {
            if (pickDrag == 0) return;
            if (!Raylib.IsMouseButtonDown(MouseButton.Left) && !Raylib.IsMouseButtonPressed(MouseButton.Left))
            {
                pickDrag = 0; pickDragId = null; pickDragSet = null;
                batching = false;
                if (batchRebuild) { batchRebuild = false; RequestRebuild(Program.SongTime); }
                return;
            }
            if (pickDrag == 1)
            {
                pickS = Math.Clamp((mouse.X - pickRectSq.X) / pickRectSq.Width, 0f, 1f);
                pickV = 1f - Math.Clamp((mouse.Y - pickRectSq.Y) / pickRectSq.Height, 0f, 1f);
            }
            else if (pickDrag == 2) pickH = Math.Clamp((mouse.Y - pickRectBar.Y) / pickRectBar.Height, 0f, 0.9999f) * 360f;
            else pickA = Math.Clamp((mouse.X - pickRectAlpha.X) / pickRectAlpha.Width, 0f, 1f);
            pickDragSet?.Invoke(ToHex(FromHsv(pickH, pickS, pickV)) + AlphaSuffix(pickA));

            // Live preview in the game, a few times a second
            if (batchRebuild && Raylib.GetTime() - lastBatchRebuild > 0.15)
            {
                batchRebuild = false;
                lastBatchRebuild = Raylib.GetTime();
                RequestRebuild(Program.SongTime);
            }
        }

        static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

        /// <summary>The "AA" part of #RRGGBBAA, or "" when fully opaque (keeps level files as plain #RRGGBB).</summary>
        static string AlphaSuffix(float a)
        {
            int b = (int)MathF.Round(Math.Clamp(a, 0f, 1f) * 255f);
            return b >= 255 ? "" : b.ToString("X2");
        }

        /// <summary>Grey checkerboard, so transparent colours read as transparent.</summary>
        static void DrawChecker(Rectangle r, int cell)
        {
            Raylib.DrawRectangleRec(r, new Color(200, 200, 206, 255));
            var dark = new Color(130, 132, 142, 255);
            for (float cy = r.Y, j = 0; cy < r.Y + r.Height; cy += cell, j++)
                for (float cx = r.X, i = 0; cx < r.X + r.Width; cx += cell, i++)
                    if (((int)i + (int)j) % 2 == 1)
                        Raylib.DrawRectangleRec(new Rectangle(cx, cy, Math.Min(cell, r.X + r.Width - cx), Math.Min(cell, r.Y + r.Height - cy)), dark);
        }

        /// <summary>A rounded colour swatch; translucent colours get a checkerboard behind them.</summary>
        static void DrawSwatch(Rectangle r, Color c, float roundness)
        {
            if (c.A < 255)
            {
                float inset = MathF.Min(r.Width, r.Height) * roundness * 0.3f;
                DrawChecker(new Rectangle(r.X + inset, r.Y + inset, r.Width - 2 * inset, r.Height - 2 * inset), 6);
            }
            Raylib.DrawRectangleRounded(r, roundness, 6, c);
        }

        static (float h, float s, float v) ToHsv(Color c)
        {
            float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f;
            float max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            float h = 0;
            if (d > 1e-5f)
            {
                if (max == r) h = 60f * (((g - b) / d) % 6f);
                else if (max == g) h = 60f * ((b - r) / d + 2f);
                else h = 60f * ((r - g) / d + 4f);
            }
            if (h < 0) h += 360f;
            return (h, max <= 0 ? 0 : d / max, max);
        }

        static Color FromHsv(float h, float s, float v)
        {
            float c = v * s, hp = (h % 360f) / 60f, x = c * (1 - Math.Abs(hp % 2 - 1)), m = v - c;
            (float r, float g, float b) = hp switch
            {
                < 1 => (c, x, 0f), < 2 => (x, c, 0f), < 3 => (0f, c, x),
                < 4 => (0f, x, c), < 5 => (x, 0f, c), _ => (c, 0f, x)
            };
            return new Color((int)MathF.Round((r + m) * 255), (int)MathF.Round((g + m) * 255), (int)MathF.Round((b + m) * 255), 255);
        }

        // Sprite picker pages: one tab per family, then pages of 4 rows inside a tab
        static readonly string[] AssetTabs = { "Notes", "Arrows", "Stars", "Shapes", "FX", "Animated", "Images" };
        string assetTab = "";
        int assetPage;
        int shapePage = -1;
        string lastShapeCurrent = "";

        /// <summary>
        /// Particle shape picker: a paged grid of live previews (a little cluster of each shape in the chosen colour,
        /// drifting on hover or when selected), with the name underneath.
        /// </summary>
        float ParticleShapeGrid(int x, float y, int w, string current, Action<string> set, string colorHex, Vector2 mouse, Rectangle area)
        {
            int cols = w >= 300 ? 4 : 3, gap = 6;
            int cell = (w - gap * (cols - 1)) / cols;
            const int rowsPerPage = 2;
            int perPage = cols * rowsPerPage;
            int pages = (ParticleShapes.Length + perPage - 1) / perPage;

            // Open on the page holding the selected shape, and follow outside changes to it
            if (shapePage < 0 || !string.Equals(current, lastShapeCurrent, StringComparison.OrdinalIgnoreCase))
            {
                lastShapeCurrent = current;
                int idx = Array.FindIndex(ParticleShapes, a => a.Equals(current, StringComparison.OrdinalIgnoreCase));
                shapePage = Math.Max(0, idx) / perPage;
            }
            shapePage = Math.Clamp(shapePage, 0, pages - 1);
            if (pages > 1)
            {
                if (SmallButton(new Rectangle(x, y, 36, 26), "<", false, shapePage > 0, 18, area)) shapePage--;
                Ui.TextCentered($"Page {shapePage + 1} / {pages}", x + w / 2f, y + 3, 17, Theme.TextDim, Ui.Body);
                if (SmallButton(new Rectangle(x + w - 36, y, 36, 26), ">", false, shapePage < pages - 1, 18, area)) shapePage++;
                y += 34;
            }

            Color col = Program.ResolveColor(colorHex, Theme.Accent);
            col.A = 255;
            float time = (float)Raylib.GetTime();
            int first = shapePage * perPage;
            int countOnPage = Math.Min(perPage, ParticleShapes.Length - first);
            for (int k = 0; k < countOnPage; k++)
            {
                string shape = ParticleShapes[first + k];
                var r = new Rectangle(x + (k % cols) * (cell + gap), y + (k / cols) * (cell + 22 + gap), cell, cell);
                bool isCurrent = string.Equals(shape, current, StringComparison.OrdinalIgnoreCase);
                bool hover = Clickable(r, mouse, area);
                Raylib.DrawRectangleRounded(r, 0.15f, 6, isCurrent ? new Color(70, 30, 36, 255) : new Color(26, 28, 44, 255));
                Raylib.DrawRectangleRoundedLinesEx(r, 0.15f, 6, isCurrent || hover ? 2 : 1, isCurrent ? Theme.Accent : hover ? Theme.AccentSoft : new Color(70, 74, 100, 255));

                // One large particle in the middle with two small ones around it
                bool live = hover || isCurrent;
                float tt = live ? time : 0.6f;
                var c = new Vector2(r.X + cell / 2f, r.Y + cell / 2f);
                float big = cell * 0.17f;
                float rot = live ? tt * 60f : 20f;
                // Clip the previews to the cell (and to the scrolling panel, so nothing draws over the headers)
                float clipX0 = Math.Max(r.X + 2, area.X), clipY0 = Math.Max(r.Y + 2, area.Y);
                float clipX1 = Math.Min(r.X + r.Width - 2, area.X + area.Width), clipY1 = Math.Min(r.Y + r.Height - 2, area.Y + area.Height);
                if (area.Height <= 0) { clipX0 = r.X + 2; clipY0 = r.Y + 2; clipX1 = r.X + r.Width - 2; clipY1 = r.Y + r.Height - 2; }
                Raylib.BeginScissorMode((int)clipX0, (int)clipY0, Math.Max(0, (int)(clipX1 - clipX0)), Math.Max(0, (int)(clipY1 - clipY0)));
                Program.DrawParticleShape(shape, c + new Vector2(cell * 0.24f, -cell * 0.22f) + new Vector2(0f, MathF.Sin(tt * 2.1f) * 3f),
                                          new Vector2(60f, -40f), big * 0.5f, rot * 1.3f + 40f, Theme.WithAlpha(col, 0.7f));
                Program.DrawParticleShape(shape, c + new Vector2(-cell * 0.26f, cell * 0.2f) + new Vector2(0f, MathF.Sin(tt * 1.7f + 1f) * 3f),
                                          new Vector2(-50f, 30f), big * 0.42f, -rot + 15f, Theme.WithAlpha(col, 0.55f));
                Program.DrawParticleShape(shape, c + new Vector2(0f, MathF.Sin(tt * 1.3f) * 2f), new Vector2(80f, -20f), big, rot, col);
                Raylib.EndScissorMode();
                if (area.Height > 0) Raylib.BeginScissorMode((int)area.X, (int)area.Y, (int)area.Width, (int)area.Height);

                Ui.TextCentered(Ui.Fit(shape, cell, 15, Ui.Body), r.X + cell / 2f, r.Y + cell + 2, 15, isCurrent ? Theme.Text : Theme.TextFaint, Ui.Body);
                if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left)) { set(shape); lastShapeCurrent = shape; }
            }
            int rows = (countOnPage + cols - 1) / cols;
            return y + rows * (cell + 22 + gap) + 4;
        }
        string lastGridCurrent = "";

        static string AssetCategory(string name)
        {
            string n = name.ToLowerInvariant();
            if (n.StartsWith("note_")) return "Notes";
            if (n.StartsWith("arrow")) return "Arrows";
            if (n.StartsWith("star_")) return "Stars";
            if (n.StartsWith("geo_")) return "Shapes";
            if (n.StartsWith("fx_")) return "FX";
            if (n.StartsWith("anim_")) return "Animated";
            return "Images";
        }

        string[] AssetsInTab(string tab)
        {
            var list = assets.Where(a => AssetCategory(a) == tab);
            // The note tag is the staple: always first in its tab
            return list.OrderBy(a => a.Equals("note_tag", StringComparison.OrdinalIgnoreCase) ? 0 : a.Equals("note_marker", StringComparison.OrdinalIgnoreCase) ? 1 : 2).ThenBy(a => a).ToArray();
        }

        float AssetGrid(int x, float y, int w, string current, Action<string> set, Vector2 mouse, Rectangle area)
        {
            if (assets.Length == 0)
            {
                Ui.Text("No PNGs found in Assets/ or Assets/Decorations/", x, y, 18, Theme.TextFaint, Ui.Body);
                return y + 30;
            }
            int cols = 5, gap = 6;
            int cell = (w - gap * (cols - 1)) / cols;
            const int rowsPerPage = 4;
            int perPage = cols * rowsPerPage;

            // Jump to the tab/page of the selected sprite whenever the selection changes from outside the grid
            if (!string.Equals(current, lastGridCurrent, StringComparison.OrdinalIgnoreCase) || assetTab.Length == 0)
            {
                lastGridCurrent = current;
                if (!string.IsNullOrEmpty(current) && assets.Contains(current, StringComparer.OrdinalIgnoreCase))
                {
                    assetTab = AssetCategory(current);
                    int idx = Array.FindIndex(AssetsInTab(assetTab), a => a.Equals(current, StringComparison.OrdinalIgnoreCase));
                    assetPage = Math.Max(0, idx) / perPage;
                }
                else if (assetTab.Length == 0) { assetTab = "Notes"; assetPage = 0; }
            }

            // Tabs (wrapping pills), empty families hidden
            float tx = x, ty = y;
            const float pillH = 28;
            foreach (var tab in AssetTabs)
            {
                int count = assets.Count(a => AssetCategory(a) == tab);
                if (count == 0) continue;
                string label = $"{tab} {count}";
                float pw = Ui.Measure(label, 16, Ui.Body).X + 18;
                if (tx + pw > x + w) { tx = x; ty += pillH + 6; }
                if (SmallButton(new Rectangle(tx, ty, pw, pillH), label, tab == assetTab, true, 16, area) && tab != assetTab)
                {
                    assetTab = tab;
                    assetPage = 0;
                }
                tx += pw + 6;
            }
            y = ty + pillH + 10;

            var shown = AssetsInTab(assetTab);
            if (shown.Length == 0) { assetTab = AssetTabs.First(t => assets.Any(a => AssetCategory(a) == t)); shown = AssetsInTab(assetTab); }
            int pages = Math.Max(1, (shown.Length + perPage - 1) / perPage);
            assetPage = Math.Clamp(assetPage, 0, pages - 1);
            if (pages > 1)
            {
                if (SmallButton(new Rectangle(x, y, 36, 26), "<", false, assetPage > 0, 18, area)) assetPage--;
                Ui.TextCentered($"Page {assetPage + 1} / {pages}", x + w / 2f, y + 3, 17, Theme.TextDim, Ui.Body);
                if (SmallButton(new Rectangle(x + w - 36, y, 36, 26), ">", false, assetPage < pages - 1, 18, area)) assetPage++;
                y += 34;
            }
            int first = assetPage * perPage;
            int countOnPage = Math.Min(perPage, shown.Length - first);
            for (int k = 0; k < countOnPage; k++)
            {
                int i = first + k;
                var r = new Rectangle(x + (k % cols) * (cell + gap), y + (k / cols) * (cell + 22 + gap), cell, cell);
                bool isCurrent = string.Equals(shown[i], current, StringComparison.OrdinalIgnoreCase);
                bool hover = Clickable(r, mouse, area);
                Raylib.DrawRectangleRounded(r, 0.15f, 6, isCurrent ? new Color(70, 30, 36, 255) : new Color(26, 28, 44, 255));
                Raylib.DrawRectangleRoundedLinesEx(r, 0.15f, 6, isCurrent || hover ? 2 : 1, isCurrent ? Theme.Accent : hover ? Theme.AccentSoft : new Color(70, 74, 100, 255));
                var tex = Program.GetTexture(shown[i]);
                if (tex.Id != 0)
                {
                    float s = (cell - 14) / (float)Math.Max(tex.Width, tex.Height);
                    var center = new Vector2(r.X + cell / 2f, r.Y + cell / 2f);
                    bool isAnim = ProceduralDecorations.IsAnimated(tex.Id);

                    if (isAnim && (hover || isCurrent))
                        ProceduralDecorations.TryDrawAnimated(tex.Id, center, s, 0f, Color.White, (float)Raylib.GetTime(), Ui.BeatPulse);
                    else
                        Ui.TextureCentered(tex, center.X, center.Y, s, Color.White);

                    if (isAnim)
                        Raylib.DrawCircleV(new Vector2(r.X + cell - 9, r.Y + 9), 4f, Theme.Perfect);
                }
                Ui.TextCentered(Ui.Fit(shown[i], cell, 15, Ui.Body), r.X + cell / 2f, r.Y + cell + 2, 15, isCurrent ? Theme.Text : Theme.TextFaint, Ui.Body);
                if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left)) set(shown[i]);
            }
            int rows = (countOnPage + cols - 1) / cols;
            return y + rows * (cell + 22 + gap) + 4;
        }

        // =====================================================================
        //  Event list
        // =====================================================================
        void DrawEventList(int x, int w, Vector2 mouse)
        {
            RefreshEventTimes();
            int top = ListTop;
            Raylib.DrawRectangle(PanelX + 4, top - 6, PanelWidth - 4, 2, new Color(255, 255, 255, 30));
            Ui.Text($"EVENTS ({Events.Count})", x, top, 22, Theme.Accent);
            Ui.TextRight("click to jump", x + w, top + 3, 17, Theme.TextFaint, Ui.Body);

            var area = new Rectangle(PanelX + 4, top + 30, PanelWidth - 8, ScreenH - 50 - (top + 30));
            const int rowH = 30;
            float max = Math.Max(0, eventTimes.Count * rowH - area.Height);
            if (Raylib.CheckCollisionPointRec(mouse, area)) listScroll -= Raylib.GetMouseWheelMove() * rowH * 2;
            listScroll = Math.Clamp(listScroll, 0, max);

            Raylib.BeginScissorMode((int)area.X, (int)area.Y, (int)area.Width, (int)area.Height);
            for (int row = 0; row < eventTimes.Count; row++)
            {
                float ry = area.Y + row * rowH - listScroll;
                if (ry < area.Y - rowH || ry > area.Y + area.Height) continue;
                var (index, time) = eventTimes[row];
                var o = Events[index] as JsonObject;
                if (o == null) continue;

                var r = new Rectangle(area.X + 6, ry, area.Width - 12, rowH - 3);
                bool hover = Clickable(r, mouse, area);
                bool isSel = IsSelected(index);
                if (isSel || hover) Raylib.DrawRectangleRounded(r, 0.3f, 6, isSel ? new Color(80, 32, 38, 255) : new Color(36, 38, 58, 255));
                bool past = time < Program.SongTime - 0.01f;

                DrawMarker(o, new Vector2(r.X + 14, ry + rowH / 2f - 1), 7, false);
                string when = o["Bar"] != null ? $"{GetInt(o, "Bar", 1)}.{GetNum(o, "Beat", 1):0.##}" : $"{time:0.00}s";
                Ui.Text(when, r.X + 30, ry + 5, 18, past ? Theme.TextFaint : Theme.Text, Ui.Body);
                Ui.Text(Ui.Fit(Describe(o), r.Width - 110, 18, Ui.Body), r.X + 100, ry + 5, 18, past ? Theme.TextFaint : Theme.TextDim, Ui.Body);

                if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left))
                {
                    if (Shift) SelectListRange(row);
                    else if (Ctrl) SelectEvent(index, toggle: true);
                    else
                    {
                        SelectEvent(index);
                        Seek(Math.Max(-Program.LeadInTime, time - StepSeconds(Math.Max(0, time - 1), 1)));
                    }
                }
            }
            Raylib.EndScissorMode();
        }

        string Describe(JsonObject o)
        {
            string type = Type(o);
            return type switch
            {
                "SpawnDecoration" or "SpawnArrow" => $"Sprite {GetStr(o, "TextureName") ?? "arrow"}" + (GetBool(o, "IsStatic", false) ? " (static)" : ""),
                "SpawnText" => $"Text \"{(GetStr(o, "Text") ?? "").Replace("\n", " ")}\"",
                "PulseColor" => $"Pulse {GetStr(o, "Target") ?? "Background"} {GetStr(o, "ColorHex")}",
                "AnimateColor" => $"Colour {GetStr(o, "Target") ?? "Background"} -> {GetStr(o, "ColorHex")}",
                "AnimateDecoration" => $"Animate {GetStr(o, "TargetID") ?? GetStr(o, "ID")}",
                "ToggleBassClef" => GetBool(o, "ToggleState", false) ? "Bass clef on" : "Bass clef off",
                "ToggleStaveBackdrop" => GetBool(o, "ToggleState", false) ? "Backdrop on" : "Backdrop off",
                "ToggleLowNoteGuide" => GetBool(o, "ToggleState", false) ? "Low guide on" : "Low guide off",
                "ToggleHighNoteGuide" => GetBool(o, "ToggleState", false) ? "High guide on" : "High guide off",
                "ToggleKeyHints" => GetBool(o, "ToggleState", true) ? "Key hints on" : "Key hints off",
                "AnimateEffect" => $"Effect {GetStr(o, "EffectName") ?? "?"} -> {GetNum(o, "Intensity", 0):0.##}",
                "PulseEffect" => $"Effect pulse {GetStr(o, "EffectName") ?? "?"} {GetNum(o, "Intensity", 0):0.##}",
                "SpawnParticles" => $"Particles ({GetStr(o, "ParticleShape") ?? "Circle"}, {GetStr(o, "ParticleSource") ?? "Point"})",
                "SpawnGradient" => $"Gradient {GetStr(o, "GradientStyle") ?? "Bottom"} ({GetStr(o, "GradientLayer") ?? "Behind Stave"})",
                "ToggleBeatPulse" => GetBool(o, "ToggleState", true) ? "Auto pulse on" : "Auto pulse off",
                "KeyChange" => $"Key -> {StaffMath.KeyName(GetInt(o, "KeySignature", 0), GetBool(o, "IsMinor", false))}",
                "SpellNote" => $"Spell {GetStr(o, "Accidental") ?? "Sharp"}" + (o["TargetPitch"] != null ? $" (MIDI {GetInt(o, "TargetPitch", 60)})" : ""),
                "SetRhythm" => (GetStr(o, "RhythmMode") ?? "Default") switch
                {
                    "Pattern" => $"Rhythm [{GetStr(o, "RhythmPattern") ?? "1, 2, 3, 4"}]",
                    "Off" => "Auto-pulse off",
                    _ => "Default beat pulse"
                },
                "ManualPulse" => $"Manual pulse ({GetNum(o, "PulseStrength", 1.0):0.0}x)",
                _ => type
            };
        }

        // =====================================================================
        //  Help & tooltips
        // =====================================================================
        static void Tooltip(Vector2 mouse, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string[] lines = text.Split('\n');
            float maxW = 0f;
            foreach (var line in lines) maxW = Math.Max(maxW, Ui.Measure(line, 18, Ui.Body).X);
            const float lineH = 22f;
            float h = lines.Length * lineH + 10f;
            float x = Math.Min(mouse.X + 18, Raylib.GetScreenWidth() - 480 - maxW - 20);
            float y = Math.Min(mouse.Y + 18, Raylib.GetScreenHeight() - h - 10);
            var r = new Rectangle(Math.Max(6, x), Math.Max(6, y), maxW + 16, h);
            Raylib.DrawRectangleRounded(r, 0.25f, 6, new Color(10, 12, 22, 240));
            Raylib.DrawRectangleRoundedLinesEx(r, 0.25f, 6, 1, Theme.Accent);
            for (int i = 0; i < lines.Length; i++)
                Ui.Text(lines[i], r.X + 8, r.Y + 5 + i * lineH, 18, lines[i].StartsWith("> ") ? Theme.Accent : Theme.Text, Ui.Body);
        }

        void DrawHelp()
        {
            (string key, string what)[] lines =
            {
                ("1 - 7", "Select / Sprite / Text / Colour / FX / Clef / Particle tool"),
                ("Click", "Place a new object with the current tool"),
                ("Right-click, E", "Edit the object you just placed (Select tool)"),
                ("Drag", "Move a sprite or timeline marker (snaps to the grid)"),
                ("Shift + click", "Pulse tool: pulse every beat of the bar"),
                ("Wheel, Left/Right", "Scrub by the snap size (hold Shift: one bar)"),
                ("Up / Down", "Move the selection one staff step"),
                ("G", "Cycle snap: 1, 1/2, 1/4, 1/8 (triplets: 1, 1/3, 1/6, 1/12)"),
                ("T", "Switch the snap between straight and triplet"),
                ("Colour swatch", "Open the picker. Right-click a preset to save into it"),
                ("Opacity bar", "Drag left to make the colour translucent (saved as #RRGGBBAA)"),
                ("Delete", "Delete the selection"),
                ("Cmd/Ctrl + D", "Duplicate one grid step later"),
                ("Cmd/Ctrl + C, V", "Copy, then paste at the playhead"),
                ("Cmd/Ctrl + Z, Y", "Undo, redo (Shift + Z also redoes)"),
                ("Cmd/Ctrl + S", "Save (sorted by time, old file kept as .bak)"),
                ("Space / Home", "Play or pause / back to the start"),
                ("H", "Show or hide this list"),
                ("F1", "Hide the editor"),
            };
            float w = 900, h = lines.Length * 32 + 90;
            var r = new Rectangle((ScreenW - PanelWidth - w) / 2, (ScreenH - h) / 2, w, h);
            Ui.Panel(r, 0.05f);
            Ui.Text("SHORTCUTS", r.X + 30, r.Y + 22, 28, Theme.Accent);
            for (int i = 0; i < lines.Length; i++)
            {
                float y = r.Y + 70 + i * 32;
                Ui.Text(lines[i].key, r.X + 30, y, 20, Theme.Accent, Ui.Body);
                Ui.Text(Ui.Fit(lines[i].what, w - 270, 20, Ui.Body), r.X + 240, y, 20, Theme.Text, Ui.Body);
            }
            if (Raylib.IsMouseButtonPressed(MouseButton.Left) && !Raylib.CheckCollisionPointRec(Raylib.GetMousePosition(), r) && Raylib.GetMousePosition().X < PanelX)
                showHelp = false;
        }
    }
#else
    /// <summary>Zero-cost stub used in player builds when DEV_TOOLS is not defined.</summary>
    class LevelEditor
    {
        public bool IsOpen { get => false; set { } }
        public bool Paused => false;
        public bool Dirty => false;
        public bool HasLevel => false;
        public string JsonPath => "";
        public int PanelWidth => 0;
        public bool WantsKeyboard => false;
        public bool OwnsMouse(Vector2 m) => false;
        public void Init() { }
        public void Toggle() { }
        public void OpenLevel(string path) { }
        public string GetPreviewJson() => "";
        public bool TakeRebuildRequest(out string json, out float time) { json = ""; time = 0f; return false; }
        public void Draw() { }
    }
#endif
}