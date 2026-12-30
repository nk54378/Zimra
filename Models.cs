using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Raylib_cs;

namespace RhythmGameUI
{
    enum GameState { MainMenu, LevelSelect, WorldSelect, LevelList, CharacterSelect, Playing, EndScreen, Cutscene, PracticeRoom, GuidedPractice }
    enum SymbolType { Whole, Half, Quarter, Eighth, Sixteenth }
    enum Judgement { Perfect, Good, Okay, Miss }

    // ------------------------------------------------------------------
    //  JSON level format (unchanged field names, so existing levels load)
    // ------------------------------------------------------------------
    class LevelEvent
    {
        public float TimeSeconds { get; set; }
        public string? EventType { get; set; }
        public string? ID { get; set; }
        public string? TextureName { get; set; }
        public bool? FollowStave { get; set; }
        

        // Musical position (overrides TimeSeconds when present)
        public int? Bar { get; set; }
        public double? Beat { get; set; }
        public int? StaffStep { get; set; }

        public float? XOffset { get; set; }
        public float? YOffset { get; set; }
        public float? Scale { get; set; }
        public float? Rotation { get; set; }
        public string? ColorHex { get; set; }
        public float Duration { get; set; }
        public bool? ToggleState { get; set; }
        public List<int>? Diffs { get; set; }
        
        // Stave notation overrides (KeyChange & SpellNote)
        public int? KeySignature { get; set; }         // -7 (Cb/Abm) .. +7 (C#/A#m)
        public bool? IsMinor { get; set; }             // Minor center for contextual spelling
        public string? Accidental { get; set; }        // "Sharp", "Flat", or "Natural"
        public int? TargetPitch { get; set; }          // Optional exact MIDI pitch for SpellNote

        // Static spawning and lifetimes
        public bool? IsStatic { get; set; }
        public int? LeaveBar { get; set; }
        public double? LeaveBeat { get; set; }

        // Beat-synced durations
        public double? DurationBeats { get; set; }
        public double? FadeInBeats { get; set; }
        public double? HoldBeats { get; set; }
        public double? FadeOutBeats { get; set; }

        // Continuous animation
        public float? SpinSpeed { get; set; }
        public float? BobSpeed { get; set; }
        public float? BobAmplitude { get; set; }

        // Text and colour targets
        public string? Target { get; set; }
        public string? Text { get; set; }
        public int? FontSize { get; set; }
        public int? OutlineThickness { get; set; }
        public string? OutlineColorHex { get; set; }
        public bool? IsBold { get; set; }
        public bool? IsUnderlined { get; set; }
        public string? EffectName { get; set; }
        public float? Intensity { get; set; }
        public float? Angle { get; set; }

        // Individual object targeting
        public int? TargetBar { get; set; }
        public double? TargetBeat { get; set; }
        public int? TargetStaffStep { get; set; }
        public string? TargetID { get; set; }

        public int? FilterMode { get; set; }
        public bool? IsAdditive { get; set; }

        // Low/high note guide toggles: optional effects when the guide switches (defaults: switching off shakes and bursts)
        public float? GuideShake { get; set; }         // screen shake strength, 0 = none
        public bool? GuideBurst { get; set; }          // particle burst along the stave
        public bool? GuideFlash { get; set; }          // expanding rings from the hit line

        // Particles
        public string? ParticleShape { get; set; }     // Circle, Spark, Star, Diamond, Triangle, Square, Ring, Note
        public string? ParticleSource { get; set; }    // Point, HitLine, BottomEdge, TopEdge, LeftEdge, RightEdge, FullScreen, Character
        public int? ParticleCount { get; set; }
        public float? ParticleSpeed { get; set; }
        public float? ParticleSpread { get; set; }     // Cone spread in degrees (0 = laser, 360 = full circle)
        public float? ParticleSize { get; set; }
        public float? ParticleLifetime { get; set; }
        public float? ParticleGravity { get; set; }    // + falls down, - floats up, 0 = zero-G
        public float? ParticleOpacity { get; set; }    // 0.0 to 1.0
        public string? EndColorHex { get; set; }       // Optional colour to fade into over lifetime

        // Gradients

        public string? GradientStyle { get; set; }     // Bottom, Top, Left, Right, Floor Glow, Top & Bottom, Edges, Full Vertical, Full Horizontal
        public string? GradientLayer { get; set; }     // Behind Stave, Above Stave, Foreground
        public float? GradientOpacity { get; set; }    // 0.0 to 1.0
        public float? GradientSize { get; set; }       // 0.05 to 1.0 (fraction of screen height/width)
        public float? GradientBeatPulse { get; set; }  // 0.0 to 1.0 (how strongly it breathes on the beat)

        // Rhythm
        public string? RhythmMode { get; set; }        // Default, Pattern, Off
        public string? RhythmPattern { get; set; }     // Comma-separated 1-based beats in a bar, e.g. "1, 2, 3.5, 4"
        public float? PulseStrength { get; set; }      // 0.0 to 2.0 (default 1.0)

        // Freestyle
        public int? TargetPoints { get; set; }         // Points needed to complete the freestyle section
        public string? FreestyleStyle { get; set; }    // e.g. "Major", "Minor", or default
        
        // ---- Calculated at load time (never written back to JSON) ----
        [JsonIgnore] public float TargetTimeSeconds;
        [JsonIgnore] public float FadeInSec, HoldSec, FadeOutSec;
        [JsonIgnore] public float DespawnSec = -1f;
        [JsonIgnore] public int SourceIndex = -1;
    }

    class FreestyleSection
        {
            public float StartTime, EndTime;
            public int TargetPoints = 400;
            public string Style = "Auto";
            public int EarnedPoints;
            public bool Completed;
            public float RunCooldownTimer;
            public readonly Dictionary<int, float> PitchCooldowns = new();
        }

    class LevelConfig
    {
        public string? SongName { get; set; }
        public string? Author { get; set; }
        public string? Genre { get; set; }
        public string? Tip { get; set; }
        public string? PreviewImage { get; set; }
        public string[]? Banter { get; set; }
        public string? LocationName { get; set; }
        public string? InitialBackground { get; set; }
        public string? InitialFloor { get; set; }
        public string? InitialFloorColorHex { get; set; }
        public string? InitialBackgroundColorHex { get; set; }
        public string? InitialStaveColorHex { get; set; }
        public string? InitialNoteColorHex { get; set; }
        public float? AudioSyncOffset { get; set; }
        /// <summary>"Auto" (default): notes on a 1/3-beat grid are written as triplets. "Off": always straight rhythms.</summary>
        public string? Triplets { get; set; }
        public List<LevelEvent>? Events { get; set; }
        public bool InitialBassClef { get; set; }
        public bool InitialLowNoteGuide { get; set; }
        public bool InitialHighNoteGuide { get; set; }
        /// <summary>Briefly flash the sharp/flat that the key signature implies before such notes (on unless the level says otherwise).</summary>
        public bool InitialKeyHints { get; set; } = true;
    }

    /// <summary>Lenient JSON settings shared by the game and the editor.</summary>
    static class LevelJson
    {
        public static readonly JsonSerializerOptions Read = new()
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            Converters = { new LenientIntConverter() }
        };

        public static readonly JsonDocumentOptions Document = new()
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };

        /// <summary>Accepts 2, 2.0 and "2" for integer fields (hand-written JSON often mixes them).</summary>
        sealed class LenientIntConverter : JsonConverter<int>
        {
            public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType == JsonTokenType.String && double.TryParse(reader.GetString(),
                        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double s))
                    return (int)Math.Round(s);
                if (reader.TokenType == JsonTokenType.Number)
                    return reader.TryGetInt32(out int i) ? i : (int)Math.Round(reader.GetDouble());
                throw new JsonException("Expected a number.");
            }

            public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
        }
    }

    class GameEvent
    {
        public LevelEvent Data { get; set; } = new LevelEvent();
        public bool HasTriggered;
    }

    // ------------------------------------------------------------------
    //  Runtime objects
    // ------------------------------------------------------------------
    class Decoration
    {
        public string ID = "";
        public int SourceIndex = -1;            // Index of the event in the JSON "Events" array
        public float SpawnTime;
        public Texture2D Texture;
        public float XOffset, YOffset, Scale = 1f, Rotation;
        public Color Tint = Color.White;
        public bool FollowStave;
        public string? ColorHex { get; set; }
        public string? OutlineColorHex { get; set; }

        public bool IsStatic;
        public float DespawnTime = -1f;          // -1 = never despawns
        public float FadeInSec, FadeOutSec;

        public float SpinSpeed, BobSpeed, BobAmplitude;
        public bool IsAdditive;

        // AnimateDecoration tween
        public bool IsAnimating;
        public float AnimStartTime, AnimDuration;
        public float StartXOffset, TargetXOffset, StartYOffset, TargetYOffset;
        public float StartScale, TargetScale, StartRot, TargetRot;
        public Color StartColor, TargetColor;

        // Text
        public bool IsText;
        public string Text = "";
        public int FontSize = 30;
        public int OutlineThickness;
        public Color OutlineColor = Color.Black;
        public bool IsBold, IsUnderlined;

        public ColorTracker? CustomColor;

        // Filled in every frame by the renderer so the editor can click on things
        public Rectangle LastBounds;
        public bool WasDrawn;
    }

    /// <summary>
    /// Colour with two independent layers: a base colour (changed by AnimateColor)
    /// and a pulse overlay (PulseColor) that always returns to the live base colour.
    /// All times are absolute song times, so events can be replayed when seeking.
    /// </summary>
    class ColorTracker
    {
        public Color Current { get; private set; }
        public bool IsAdditive => pulsing && pulseActive ? pulseAdditive : baseAdditive;

        Color baseFrom, baseTo;
        string? baseFromToken, baseToToken;
        float baseStart, baseDuration;
        bool baseAdditive;

        Color pulseOrigin, pulseColor;
        string? pulseToken;
        float pulseStart, fadeIn, hold, fadeOut;
        bool pulsing, pulseAdditive, pulseActive;

        public ColorTracker(Color initial, string? initialToken = null)
        {
            baseFrom = baseTo = Current = initial;
            baseFromToken = baseToToken = initialToken;
        }

        public void AnimateTo(Color target, float startTime, float duration, bool additive = false, string? targetToken = null)
        {
            bool prevDone = baseDuration <= 0f || startTime >= baseStart + baseDuration;
            baseFrom = BaseAt(startTime);
            baseFromToken = prevDone ? baseToToken : null;
            baseTo = target;
            baseToToken = targetToken;
            baseStart = startTime;
            baseDuration = Math.Max(0f, duration);
            baseAdditive = additive;
        }

        public void Pulse(Color color, float startTime, float inSec, float holdSec, float outSec, bool additive = false, string? colorToken = null)
        {
            pulseOrigin = Evaluate(startTime);
            pulseColor = color;
            pulseToken = colorToken;
            pulseStart = startTime;
            fadeIn = Math.Max(0f, inSec);
            hold = Math.Max(0f, holdSec);
            fadeOut = Math.Max(0f, outSec);
            pulseAdditive = additive;
            pulsing = true;
        }

        public void Update(float time) => Current = Evaluate(time);

        static Color Resolve(string? token, Color fallback) =>
            token != null ? Program.ResolveColor(token, fallback) : fallback;

        Color BaseAt(float time)
        {
            Color from = Resolve(baseFromToken, baseFrom);
            Color to = Resolve(baseToToken, baseTo);
            if (baseDuration <= 0f) return time >= baseStart ? to : from;
            float t = Math.Clamp((time - baseStart) / baseDuration, 0f, 1f);
            return Lerp(from, to, t);
        }

        Color Evaluate(float time)
        {
            Color b = BaseAt(time);
            pulseActive = false;
            if (!pulsing) return b;

            Color pCol = Resolve(pulseToken, pulseColor);
            float e = time - pulseStart;
            if (e < 0f) return b;
            if (e < fadeIn) { pulseActive = true; return Lerp(pulseOrigin, pCol, e / fadeIn); }
            e -= fadeIn;
            if (e < hold) { pulseActive = true; return pCol; }
            e -= hold;
            if (e < fadeOut) { pulseActive = true; return Lerp(pCol, b, e / fadeOut); }
            return b;
        }

        public static Color Lerp(Color a, Color b, float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return new Color(
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t),
                (int)(a.A + (b.A - a.A) * t));
        }
    }

    class FloatTracker
    {
        public float Current { get; private set; }
        float baseFrom, baseTo, baseStart, baseDuration;
        float pulseOrigin, pulseValue, pulseStart, fadeIn, hold, fadeOut;
        bool pulsing;

        public FloatTracker(float initial) { baseFrom = baseTo = Current = initial; }

        public void AnimateTo(float target, float startTime, float duration)
        {
            baseFrom = BaseAt(startTime); baseTo = target;
            baseStart = startTime; baseDuration = Math.Max(0f, duration);
        }

        public void Pulse(float target, float startTime, float inSec, float holdSec, float outSec)
        {
            pulseOrigin = Evaluate(startTime); pulseValue = target; pulseStart = startTime;
            fadeIn = Math.Max(0f, inSec); hold = Math.Max(0f, holdSec); fadeOut = Math.Max(0f, outSec);
            pulsing = true;
        }

        public void Update(float time) => Current = Evaluate(time);

        float BaseAt(float time)
        {
            if (baseDuration <= 0f) return time >= baseStart ? baseTo : baseFrom;
            float t = Math.Clamp((time - baseStart) / baseDuration, 0f, 1f);
            return baseFrom + (baseTo - baseFrom) * t;
        }

        float Evaluate(float time)
        {
            float b = BaseAt(time);
            if (!pulsing) return b;
            float e = time - pulseStart;
            if (e < 0f) return b;
            if (e < fadeIn) return pulseOrigin + (pulseValue - pulseOrigin) * (e / fadeIn);
            e -= fadeIn;
            if (e < hold) return pulseValue;
            e -= hold;
            if (e < fadeOut) return pulseValue + (b - pulseValue) * (e / fadeOut);
            return b;
        }
    }

    class CompingZone
    {
        public float StartTime, EndTime;
        public HashSet<int> PitchClasses = new();
        public string ChordName = "FREESTYLE";
        public bool IsBass;
        /// <summary>The chord's notes (one per pitch, from the MIDI) with a label like "F#", used to draw the zone.</summary>
        public List<(MusicSymbol Note, string Label)> Tones = new();

        // Runtime state (reset by Chart.ResetRuntimeState)
        public float AccumulatedHoldTime;
        public bool HasStruck, MissedInitialStrike, IsScored, EnemyResolved;
        public float InitialStrikeDiff = 999f;
        public float StrikeFlashTimer;
        public bool IsBeingHeld;
    }

    class MusicSymbol
    {
        public float TimeSeconds;
        public int MidiPitch;
        public SymbolType Type;
        public bool IsDotted, IsRest;
        public float DurationSeconds;

        public int BeamGroupID = -1;
        public int ChordID = -1;
        public bool IsStemDown;

        public int TrebleStep, BassStep;
        public int Letter;             // 0=C..6=B (resolved contextually at chart load)
        public int SpelledAccidental;  // -1=flat, 0=natural, 1=sharp
        public int AccidentalToDraw;   // 0 none, 1 sharp, -1 flat, 2 natural
        public int KeyImpliedAccidental; // 1 sharp / -1 flat that the key signature supplies (not written): shown as a brief hint
        public long BeatID;

        public bool IsGhost, HasTie;
        public bool IsTriplet;              // drawn with its written (3-in-the-time-of-2) value, part of a TupletGroup

        // Staff layout
        public bool OnBassStaff;            // belongs to the bass stave (MIDI channel 3/4, or below middle C on channel 1)
        public bool HideWhenSingleStave;    // treble rest that overlaps bass notes: only shown once the bass clef is on
        public bool DrawsStem = true;       // false for the other notes of a chord, which share one stem
        public MusicSymbol? StemFrom;       // for the note that draws a chord's stem: the chord note the stem starts at
        public float TieDurationSeconds;

        // Runtime state
        public bool IsHit, IsMissed, Skipped, EnemyResolved;
        public ColorTracker? CustomColor;
        public bool IsTiedTail { get; set; }
        public MusicSymbol? HeadNote { get; set; }
        public List<MusicSymbol> TiedTails { get; set; } = new();

        public bool IsPlayable => !IsRest && !IsGhost && !IsTiedTail;
    }

    /// <summary>A run of triplet notes and rests on one stave, drawn with a "3" (over the beam, or with a bracket).</summary>
    class TupletGroup
    {
        public List<MusicSymbol> Members = new();   // notes and rests, in time order
        public bool OnBass;
    }

    class BeamGroup
    {
        public List<MusicSymbol> Notes = new();      // note nearest the beam, one per chord
        public List<MusicSymbol> FarNotes = new();   // note furthest from the beam, one per chord
        public bool HasSixteenths;
        public bool StemDown;
    }

    struct Particle
    {
        public Vector2 Pos, Vel;
        public float Life, MaxLife, Size, Rot, RotVel, Drag, Gravity;
        public Color Col;
        public bool Square;
    }
}