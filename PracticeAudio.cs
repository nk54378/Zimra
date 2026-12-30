using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using Raylib_cs;


namespace RhythmGameUI
{
    enum PracticeBackingMode { Groove, Click, Off }

    partial class Program
    {
        const int MixSampleRate = 44100;
        const string GrooveWeightsFile = "groove_weights.json";
        const string PracticeBackingFile = "practice_backing.wav";

        static PracticeBackingMode practiceBackingMode = PracticeBackingMode.Groove;
        static DrillArrangement? activeArrangement;
        static int practiceRatingThisRun; // 0 = unrated, +1 = rewarded, -1 = punished

        // =====================================================================
        //  Arrangement & Thompson Sampling Bandit (Transitions + Flavours)
        // =====================================================================
        record ChordStep(string Id, int SemitoneOffset, int[] Intervals, string Tag, bool Adventurous, string Role, bool PureTriadCore = true);
        record BarHarmonicSlot(
            ChordStep Main,
            ChordStep? Pickup = null,
            double PickupBeat = 4.0,
            bool IsAnticipation = false,
            bool IsPassingFill = false,
            int? BassOffsetOverride = null,
            bool IsDoubleTime = false);     // Two full chords per bar (beats 1 and 3), e.g. afrobeats I-IV | V-IV

        record ProgressionDef(string Id, string Name, bool Adventurous, BarHarmonicSlot[] Slots);
        record GrooveDef(
            string Id,
            string Name,
            bool Adventurous,
            float Swing,
            int[] Kick16,
            int[] Snare16,
            int[] Hat16,
            int[] OpenHat16,
            bool ClapBackbeat = false,
            float SnareVerbMult = 1.0f,
            float ClapThrowDelay = 0.0f,
            int ThrowEveryBars = 2,
            string? StyleOverride = null,
            int? TempoBandOverride = null,
            // Optional second bar for two-bar (half-time) patterns: odd bars use these instead of Kick16/Snare16.
            // Hats stay one bar long. Both bars are still exactly 16 steps, so loops stay beat-aligned.
            int[]? Kick16B = null,
            int[]? Snare16B = null);

        static string GrooveStyleId(GrooveDef g) => string.IsNullOrEmpty(g.StyleOverride) ? g.Id : g.StyleOverride;
        record PaletteDef(
            string Id,
            string Name,
            bool Adventurous,
            string BassType,
            string PadType,
            float SidechainDepth,
            string CompStyle = "StrumHold",
            float DelayMix = 0.16f,
            float ReverbSend = 0.25f,
            float ChorusMix = 0.18f);

        class HarvestedFileDto
        {
            public List<HarvestedPresetDto>? Presets { get; set; }
            public List<HarvestedGrooveDto>? Grooves { get; set; }
            public List<HarvestedMelodyDto>? Melodies { get; set; }
        }

        class HarvestedMelodyDto
        {
            public string? Id { get; set; }
            public string? Genre { get; set; }
            public int Bpm { get; set; }
            public int[][]? Slots { get; set; }   // [start16, len16] within a 2-bar window (0..31)
            public int[]? Semis { get; set; }     // Interval in semitones between consecutive notes
            public string? Source { get; set; }
        }

        class HarvestedPresetDto
        {
            public string? Id { get; set; }
            public string[]? Chords { get; set; }
            public string[]? Genres { get; set; }
        }

        class HarvestedGrooveDto
        {
            public string? Id { get; set; }
            public string? Name { get; set; }
            public bool Adventurous { get; set; }
            public float Swing { get; set; }
            public int[]? Kick16 { get; set; }
            public int[]? Snare16 { get; set; }
            public int[]? Hat16 { get; set; }
            public int[]? OpenHat16 { get; set; }
            public bool ClapBackbeat { get; set; }
            public int? TempoBand { get; set; }
            public string? Genre { get; set; }
            public int Bpm { get; set; }
        }

        static PresetDef[] allPresets = Array.Empty<PresetDef>();
        static readonly List<GrooveDef> harvestedGrooves = new();
        static bool harvestedPatternsLoaded;

        static string CanonicalGrooveStyle(string? genre) => (genre ?? "").Trim().ToLowerInvariant() switch
        {
            "halftime" or "adv_halftime"       => "adv_halftime",
            "liquid_riddim" or "riddim_liquid" => "riddim_liquid",
            "dnb" or "dnb_liquid"              => "dnb_liquid",
            "house"                            => "bass_house",
            "garage" or "ukg" or "ukg_2step"   => "ukg_2step",
            "lofi" or "chill_lofi"             => "chill_lofi",
            "festival" or "hard_4floor"        => "hard_4floor",
            "hardstyle"                        => "hardstyle",
            "boombap" or "boom_bap" or "hiphop" => "boom_bap",
            "neosoul" or "neo_soul" or "rnb"   => "neo_soul",
            "bossa" or "bossa_nova" or "latin_jazz" => "bossa_nova",
            "bedroom" or "bedroom_pop" or "indie" => "bedroom_pop",
            "dubstep" or "deep_dubstep"        => "deep_dubstep",
            "afrobeats"                        => "afrobeats",
            "ambient" or "cinematic" or "ambient_cinematic" => "ambient_cinematic",
            "funk" or "funk_pocket"            => "funk_pocket",
            "chill_ukg" or "chill_garage"      => "chill_ukg",
            "pop" or "pop_backbeat"            => "pop_backbeat",
            ""                                 => "pop_backbeat",
            var other                          => other,
        };

        static void EnsureHarvestedPatternsLoaded()
        {
            if (harvestedPatternsLoaded) return;
            harvestedPatternsLoaded = true;
            allPresets = SafePresets;

            string[] candidates =
            {
                Path.Combine("Assets", "PracticeSamples", "harvested_patterns.json"),
                SavePath("harvested_patterns.json"),
                "harvested_patterns.json",
            };
            string? path = candidates.FirstOrDefault(File.Exists);
            if (path == null) return;

            

            try
            {
                var dto = JsonSerializer.Deserialize<HarvestedFileDto>(
                    File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (dto == null) return;

                var mergedPresets = new List<PresetDef>(SafePresets);
                var usedPresetIds = new HashSet<string>(SafePresets.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);

                if (dto.Presets != null)
                {
                    foreach (var p in dto.Presets)
                    {
                        if (string.IsNullOrWhiteSpace(p.Id) || usedPresetIds.Contains(p.Id)) continue;
                        if (p.Chords is not { Length: >= 2 } || !p.Chords.All(ChordLib.ContainsKey)) continue;

                        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (p.Genres != null)
                        {
                            foreach (string raw in p.Genres.Where(x => !string.IsNullOrWhiteSpace(x)))
                            {
                                tags.Add(raw.Trim());
                                tags.Add(CanonicalGrooveStyle(raw));
                            }
                        }
                        if (tags.Count == 0) tags.Add("pop");

                        mergedPresets.Add(new PresetDef(p.Id.Trim(), p.Chords, tags.ToArray()));
                        usedPresetIds.Add(p.Id.Trim());
                    }
                }
                allPresets = mergedPresets.ToArray();

                var usedGrooveIds = new HashSet<string>(Grooves.Select(g => g.Id), StringComparer.OrdinalIgnoreCase);
                static int[] CleanSteps(int[]? steps, int[] fallback)
                {
                    if (steps == null) return fallback;
                    var clean = steps.Where(s => s is >= 0 and < 16).Distinct().OrderBy(s => s).ToArray();
                    return clean.Length > 0 ? clean : fallback;
                }

                if (dto.Grooves != null)
                {
                    foreach (var g in dto.Grooves)
                    {
                        if (string.IsNullOrWhiteSpace(g.Id) || usedGrooveIds.Contains(g.Id)) continue;
                        if (g.Kick16 is not { Length: > 0 } || g.Snare16 is not { Length: > 0 }) continue;

                        string style = CanonicalGrooveStyle(g.Genre);
                        int band = g.TempoBand ?? TempoBandFor(g.Bpm > 0 ? g.Bpm : 120);

                        var (verbMult, throwDelay, throwBars) = style switch
                        {
                            "riddim_liquid" => (2.3f, 0.48f, 2),
                            "hard_4floor"   => (2.0f, 0.28f, 4),
                            "ukg_2step"     => (1.4f, 0.35f, 4),
                            "prog_house"    => (1.5f, 0.00f, 2),
                            "bass_house"    => (0.8f, 0.22f, 4),
                            "amapiano"      => (1.1f, 0.00f, 2),
                            "dnb_liquid"    => (0.9f, 0.00f, 2),
                            _               => (1.0f, 0.00f, 2),
                        };

                        int[] k16  = CleanSteps(g.Kick16, new[] { 0, 8 });
                        int[] s16  = CleanSteps(g.Snare16, new[] { 4, 12 });
                        int[] h16  = CleanSteps(g.Hat16, new[] { 0, 2, 4, 6, 8, 10, 12, 14 });
                        int[] oh16 = g.OpenHat16?.Where(s => s is >= 0 and < 16).Distinct().OrderBy(s => s).ToArray() ?? Array.Empty<int>();

                        // Auto-correct 1-beat rotated dembow snares ([2,7,10,15] -> [3,6,11,14])
                        if (style == "dembow")
                        {
                            int onPhase  = s16.Count(s => s is 3 or 6 or 11 or 14);
                            int offPhase = s16.Count(s => s is 2 or 7 or 10 or 15);
                            if (offPhase > onPhase)
                            {
                                static int[] Rot4(int[] a) => a.Select(s => (s + 4) % 16).Distinct().OrderBy(s => s).ToArray();
                                k16 = Rot4(k16); s16 = Rot4(s16); h16 = Rot4(h16); oh16 = Rot4(oh16);
                            }
                        }
                        harvestedGrooves.Add(new GrooveDef(
                            Id: g.Id.Trim(),
                            Name: string.IsNullOrWhiteSpace(g.Name) ? g.Id.Trim() : g.Name.Trim(),
                            Adventurous: g.Adventurous,
                            Swing: Math.Clamp(g.Swing, 0f, 0.24f),
                            Kick16: k16,
                            Snare16: s16,
                            Hat16: h16,
                            OpenHat16: oh16,
                            ClapBackbeat: style != "dembow" && g.ClapBackbeat,
                            SnareVerbMult: verbMult,
                            ClapThrowDelay: throwDelay,
                            ThrowEveryBars: throwBars,
                            StyleOverride: style,
                            TempoBandOverride: Math.Clamp(band, 0, 3)));
                        usedGrooveIds.Add(g.Id.Trim());
                    }
                }


                // Reference melodies: rhythm + interval shapes the composer can borrow for new phrases
                harvestedMelodies.Clear();
                if (dto.Melodies != null)
                {
                    foreach (var m in dto.Melodies)
                    {
                        if (m.Slots is not { Length: >= 3 } || m.Semis == null) continue;
                        var slots = m.Slots.Where(x => x is { Length: >= 2 } && x[0] is >= 0 and < 32 && x[1] > 0)
                                           .Select(x => (Start16: x[0], Len16: Math.Min(x[1], 32 - x[0])))
                                           .GroupBy(x => x.Start16).Select(gr => gr.First())
                                           .OrderBy(x => x.Start16).ToArray();
                        if (slots.Length < 3) continue;
                        var semis = m.Semis.Take(slots.Length - 1).Select(x => Math.Clamp(x, -12, 12)).ToArray();
                        harvestedMelodies.Add(new HarvestedMotif(CanonicalGrooveStyle(m.Genre), m.Source ?? m.Id ?? "", slots, semis));
                    }
                }

                Console.WriteLine($"[Harvest] Loaded {allPresets.Length - SafePresets.Length} presets, {harvestedGrooves.Count} grooves and {harvestedMelodies.Count} melody shapes from {path}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Harvest] Failed to load {path}: {ex.Message}");
            }
        }

        class DrillArrangement
        {
            public int KeySig;
            public int Bpm;
            public int TempoBand; // 0=Chill, 1=Groove, 2=EDM, 3=Energetic
            public string HarmonyGroup = "pop";
            public string FlavorId = "diatonic_rich";
            public string ChordArmKey = "";
            public ProgressionDef Progression = null!;
            public GrooveDef Groove = null!;
            public PaletteDef Palette = null!;
            public List<string> TransitionKeys = new();
            public bool MuteBackingChords;
            public int Seed;
            /// <summary>Every note the player will play (beats from bar 1), so backing leads can stay out of its way.</summary>
            public (double Beat, double Len, int Midi, int Channel)[]? PlayerNotes;

            // --- Song form (only used by full drills; audition loops ignore it) ---
            /// <summary>Contrasting progression for "B" sections (null = the whole drill uses the main one).</summary>
            public ProgressionDef? ProgressionB;
            /// <summary>One entry per 8-bar block: 0 = main progression, 1 = ProgressionB.</summary>
            public int[]? SectionPlan;
            /// <summary>Bars per SectionPlan entry (8, or 4 for short chord drills).</summary>
            public int SectionBars = 8;
            /// <summary>Drum-less intro length in bars (the last intro bar carries the fill that brings the drums in).</summary>
            public int IntroBars;
            /// <summary>First bar of a drum breakdown (-1 = none), its length, and whether only the kick (and bass) drops.</summary>
            public int BreakStart = -1;
            public int BreakLen;
            public bool BreakKickOnly;
            public string FormName = "loop";

            public BarHarmonicSlot SlotAtBar(int barIndex)
            {
                var prog = Progression;
                if (ProgressionB != null && SectionPlan != null && SectionPlan.Length > 0 && barIndex >= 0)
                {
                    int block = Math.Min(barIndex / Math.Max(1, SectionBars), SectionPlan.Length - 1);
                    if (SectionPlan[block] == 1) prog = ProgressionB;
                }
                return prog.Slots[((barIndex % prog.Slots.Length) + prog.Slots.Length) % prog.Slots.Length];
            }

            public ChordStep ChordAtBar(int barIndex) => SlotAtBar(barIndex).Main;

            public ChordStep ChordAt(int barIndex, double beatInBar)
            {
                var slot = SlotAtBar(barIndex);
                return slot.Pickup != null && beatInBar >= slot.PickupBeat ? slot.Pickup : slot.Main;
            }

            public HashSet<int> ChordPitchClassesAt(int barIndex, double beatInBar)
            {
                int tonic = ((KeySig * 7) % 12 + 12) % 12;
                var ch = ChordAt(barIndex, beatInBar);
                var set = new HashSet<int>();
                foreach (int iv in ch.Intervals) set.Add(((tonic + ch.SemitoneOffset + iv) % 12 + 12) % 12);
                return set;
            }

            public HashSet<int> ChordPitchClassesAtBar(int barIndex) => ChordPitchClassesAt(barIndex, 0.0);
        }

        static string HarmonyGroupFor(GrooveDef g) => GrooveStyleId(g) switch
        {
            "bass_house"                                                                   => "bass_house",
            "riddim_liquid" or "liquid_half" or "adv_halftime"                             => "halftime",
            "amapiano" or "afro_swing" or "dembow"                                         => "afro_piano",
            "chill_lofi" or "ukg_2step"                                                    => "lofi_jazz",
            "edm_4otfloor" or "prog_house" or "hard_4floor" or "dnb_liquid" or "adv_break" => "edm",
            "boom_bap" or "neo_soul" or "bossa_nova" or "funk_pocket" or "chill_ukg"       => "lofi_jazz",
            "hardstyle"                                                                    => "edm",
            "deep_dubstep"                                                                 => "halftime",
            "afrobeats"                                                                    => "afro_piano",
            _                                                                              => "pop",
        };

        class BanditArm
        {
            public float Alpha { get; set; } = 1.0f; // Rewards + prior
            public float Beta  { get; set; } = 1.0f; // Punishments + prior
        }

        static Dictionary<string, BanditArm> grooveBandit = new(StringComparer.Ordinal);

        static void LoadGrooveBandit()
        {
            try
            {
                string path = SavePath(GrooveWeightsFile);
                if (File.Exists(path))
                    grooveBandit = JsonSerializer.Deserialize<Dictionary<string, BanditArm>>(File.ReadAllText(path))
                        ?? new(StringComparer.Ordinal);
            }
            catch (Exception ex) { Console.WriteLine("[Bandit] Could not load groove weights: " + ex.Message); }
        }

        static void SaveGrooveBandit()
        {
            try
            {
                WriteFileAtomic(SavePath(GrooveWeightsFile),
                    JsonSerializer.Serialize(grooveBandit, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { Console.WriteLine("[Bandit] Could not save groove weights: " + ex.Message); }
        }

        static BanditArm GetArm(string key)
        {
            if (!grooveBandit.TryGetValue(key, out var arm))
            {
                arm = new BanditArm();
                grooveBandit[key] = arm;
            }
            return arm;
        }

        // Marsaglia-Tsang Gamma(shape, 1) -> Beta(alpha, beta) for Thompson Sampling
        static float SampleStandardNormal(Random rng)
        {
            double u1 = Math.Max(1e-12, rng.NextDouble());
            double u2 = rng.NextDouble();
            return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
        }

        static float SampleGamma(float shape, Random rng)
        {
            if (shape < 1f)
                return SampleGamma(shape + 1f, rng) * MathF.Pow((float)Math.Max(1e-12, rng.NextDouble()), 1f / shape);

            double d = shape - 1.0 / 3.0;
            double c = 1.0 / Math.Sqrt(9.0 * d);
            while (true)
            {
                double x = SampleStandardNormal(rng);
                double v = 1.0 + c * x;
                if (v <= 0.0) continue;
                v = v * v * v;
                double u = rng.NextDouble();
                if (u < 1.0 - 0.0331 * (x * x) * (x * x)) return (float)(d * v);
                if (Math.Log(Math.Max(1e-12, u)) < 0.5 * x * x + d * (1.0 - v + Math.Log(v))) return (float)(d * v);
            }
        }

        static float SampleBeta(float alpha, float beta, Random rng)
        {
            float x = SampleGamma(Math.Max(0.1f, alpha), rng);
            float y = SampleGamma(Math.Max(0.1f, beta), rng);
            return x / Math.Max(1e-6f, x + y);
        }

        static T PickBanditArm<T>(string contextPrefix, IList<T> options, Func<T, string> idOf, Random rng, Func<T, float>? weightBias = null)
        {
            T best = options[0];
            float bestScore = -1f;
            foreach (var opt in options)
            {
                var arm = GetArm($"{contextPrefix}:{idOf(opt)}");
                float draw = SampleBeta(arm.Alpha, arm.Beta, rng);
                if (weightBias != null) draw *= weightBias(opt);
                if (draw > bestScore) { bestScore = draw; best = opt; }
            }
            return best;
        }

        static void RateActiveArrangement(int delta, string scope = "all")
        {
            if (activeArrangement == null || delta == 0) return;
            var a = activeArrangement;
            string band = $"b{a.TempoBand}";

            void Update(string key, float amount = 1.0f)
            {
                var arm = GetArm(key);
                if (delta > 0) arm.Alpha += amount;
                else arm.Beta += amount;
            }

            if (scope is "all" or "chords")
            {
                string hCtx = $"g:{a.HarmonyGroup}";
                bool isPreset = a.FlavorId == "preset";

                Update($"{hCtx}:mode:{(isPreset ? "preset" : "markov")}", 0.5f);

                if (isPreset)
                {
                    foreach (string presetKey in a.TransitionKeys.Distinct())
                        Update(presetKey, 1.0f);
                }
                else
                {
                    Update($"{hCtx}:flavor:{a.FlavorId}", 1.0f);
                    foreach (string moveKey in a.TransitionKeys.Distinct())
                        Update(moveKey, 0.75f);
                }
            }
            if (scope is "all" or "groove") Update($"{band}:groove:{a.Groove.Id}");
            if (scope is "all" or "synth")  Update($"{band}:pal:{a.Palette.Id}");

            practiceRatingThisRun = delta > 0 ? 1 : -1;
            SaveGrooveBandit();
        }

        // =====================================================================
        //  Expanded Chord Vocabulary & Functional Markov Graph
        // =====================================================================
        static readonly int[] Maj   = { 0, 4, 7 };
        static readonly int[] Min   = { 0, 3, 7 };
        static readonly int[] Maj7  = { 0, 4, 7, 11 };
        static readonly int[] Min7  = { 0, 3, 7, 10 };
        static readonly int[] Dom7  = { 0, 4, 7, 10 };
        static readonly int[] Add9  = { 0, 4, 7, 14 };
        static readonly int[] Min9  = { 0, 3, 7, 10, 14 };
        static readonly int[] Sus2  = { 0, 2, 7 };
        static readonly int[] Sus4  = { 0, 5, 7 };
        static readonly int[] Dim   = { 0, 3, 6 };
        static readonly int[] Dim7  = { 0, 3, 6, 9 };

        static readonly Dictionary<string, ChordStep> ChordLib = new(StringComparer.Ordinal)
        {
            // Diatonic Tonic
            ["I"]       = new("I",       0,  Maj,  "I",       false, "Tonic"),
            ["Imaj7"]   = new("Imaj7",   0,  Maj7, "Imaj7",   false, "Tonic"),
            ["Iadd9"]   = new("Iadd9",   0,  Add9, "Iadd9",   false, "Tonic"),
            ["Isus2"]   = new("Isus2",   0,  Sus2, "Isus2",   false, "Tonic", PureTriadCore: false),
            ["iii"]     = new("iii",     4,  Min,  "iii",     false, "Tonic"),
            ["iii7"]    = new("iii7",    4,  Min7, "iii7",    false, "Tonic"),
            ["vi"]      = new("vi",      9,  Min,  "vi",      false, "Tonic"),
            ["vi7"]     = new("vi7",     9,  Min7, "vi7",     false, "Tonic"),

            // Diatonic Predominant
            ["ii"]      = new("ii",      2,  Min,  "ii",      false, "Predom"),
            ["ii7"]     = new("ii7",     2,  Min7, "ii7",     false, "Predom"),
            ["ii9"]     = new("ii9",     2,  Min9, "ii9",     false, "Predom"),
            ["IV"]      = new("IV",      5,  Maj,  "IV",      false, "Predom"),
            ["IVmaj7"]  = new("IVmaj7",  5,  Maj7, "IVmaj7",  false, "Predom"),

            // Diatonic Dominant
            ["V"]       = new("V",       7,  Maj,  "V",       false, "Dom"),
            ["V7"]      = new("V7",      7,  Dom7, "V7",      false, "Dom"),
            ["Vsus4"]   = new("Vsus4",   7,  Sus4, "Vsus4",   false, "Dom", PureTriadCore: false),
            ["viidim"]  = new("viidim",  11, Dim,  "viidim",  false, "Dom"),

            // Borrowed / Modal Mixture
            ["iv"]      = new("iv",      5,  Min,  "iv",      true,  "Predom"),
            ["iv7"]     = new("iv7",     5,  Min7, "iv7",     true,  "Predom"),
            ["bIII"]    = new("bIII",    3,  Maj,  "bIII",    true,  "Color"),
            ["bVImaj7"] = new("bVImaj7", 8,  Maj7, "bVImaj7", true,  "Predom"),
            ["bVII"]    = new("bVII",    10, Maj,  "bVII",    true,  "Dom"),

            // Secondary Dominants, Passing Diminished & Tritone Sub
            ["VI7"]     = new("VI7",     9,  Dom7, "VI7",     true,  "SecDom"), // V/ii
            ["II7"]     = new("II7",     2,  Dom7, "II7",     true,  "SecDom"), // V/V
            ["III7"]    = new("III7",    4,  Dom7, "III7",    true,  "SecDom"), // V/vi
            ["III"]     = new("III",     4,  Maj,  "III",     true,  "SecDom"), // V/vi as a plain triad (andalusian / harmonic-minor colour)
            ["VI"]      = new("VI",      9,  Maj,  "VI",      true,  "SecDom"), // V/ii as a plain triad
            ["#ivdim7"] = new("#ivdim7", 6,  Dim7, "#ivdim7", true,  "SecDom"), // IV -> #ivdim7 -> V
            ["bII7"]    = new("bII7",    1,  Dom7, "bII7",    true,  "Dom"),    // Tritone sub for V7
        };

        static readonly Dictionary<string, string[]> FlavorChords = new()
        {
            ["diatonic_rich"] = new[] { "I", "Imaj7", "Iadd9", "Isus2", "ii", "ii7", "iii", "iii7", "IV", "IVmaj7", "V", "V7", "Vsus4", "vi", "vi7", "viidim" },
            ["modal_color"]   = new[] { "I", "Imaj7", "Iadd9", "ii7", "iii7", "IV", "IVmaj7", "V", "V7", "vi7", "iv", "iv7", "bIII", "bVImaj7", "bVII" },
            ["jazz_pull"]     = new[] { "Imaj7", "Iadd9", "ii7", "ii9", "iii7", "IVmaj7", "V7", "Vsus4", "vi7", "VI7", "II7", "III7", "#ivdim7", "bII7", "iv7" },
            ["aeolian_drift"] = new[] { "vi7", "IVmaj7", "Iadd9", "V", "Vsus4", "iii7", "ii7", "bVII", "bVImaj7", "bIII", "iv", "III7" },
        };

        record PresetDef(string Id, string[] Chords, string[] Genres);

        static readonly PresetDef[] SafePresets =
        {
            // Minimal / Club / Vamp (great for Bass House, Riddim, Amapiano, UKG)
            new("bass_vamp",     new[] { "vi", "vi", "vi", "bVII" },                                new[] { "bass_house", "halftime", "dnb", "garage" }),
            new("dark_house",    new[] { "vi", "vi", "IV", "III" },                                 new[] { "bass_house", "halftime", "dembow" }),
            new("dark_house_2",  new[] { "IV", "ii", "vi", "vi" },                                  new[] { "bass_house", "halftime", "dembow" }),
            new("club_minimal",  new[] { "vi", "vi", "bVImaj7", "bVII" },                           new[] { "bass_house", "halftime", "dnb", "festival" }),
            new("amapiano_vamp", new[] { "vi", "vi7", "ii7", "III", "vi7", "vi7", "IVmaj7", "V7" }, new[] { "amapiano", "afro_swing", "garage", "lofi" }),
            new("two_chord_soul",new[] { "IVmaj7", "IVmaj7", "iii7", "iii7" },                      new[] { "amapiano", "lofi", "garage", "dnb" }),
            new("afro_major",    new[] { "I", "IV", "V", "IV" },                                    new[] { "afrobeats", "afro_swing" }),

            // EDM / Melodic
            new("edm_anthem",    new[] { "vi", "IV", "I", "V" },                                    new[] { "prog_house", "edm_4otfloor", "festival", "pop" }),
            new("euphoric_edm",  new[] { "IVmaj7", "V", "vi7", "iii7", "IVmaj7", "V", "Iadd9", "Vsus4" }, new[] { "prog_house", "edm_4otfloor", "festival" }),
            new("melodic_dub",   new[] { "vi", "IV", "V", "iii7", "vi", "IV", "ii7", "Vsus4" },     new[] { "halftime", "dnb", "prog_house" }),
            new("epic_modal",    new[] { "I", "bVII", "bVImaj7", "Vsus4", "I", "bVII", "IV", "V" }, new[] { "festival", "halftime", "prog_house" }),
            new("liquid",        new[] { "vi", "vi", "iii7", "iii7", "IV", "V", "I", "I" },         new[] { "dnb", "halftime", "prog_house", "garage" }),
            new("royal_road",    new[] { "IV", "V", "iii", "vi", "ii", "V", "I", "Imaj7" },         new[] { "prog_house", "pop", "lofi", "dnb" }),
            new("take_aim",      new[] { "vi", "iii", "IV", "I", "ii", "vi", "III7", "vi" },        new[] { "halftime", "dnb", "prog_house", "pop" }),

            // Classical / Pop
            new("canon",         new[] { "I", "V", "vi", "iii", "IV", "I", "IV", "V" },             new[] { "pop", "prog_house", "edm_4otfloor" }),
            new("fifties",       new[] { "I", "vi7", "ii7", "V" },                                  new[] { "pop", "lofi" }),
            new("circle_diat",   new[] { "vi7", "ii7", "V", "Imaj7" },                              new[] { "lofi", "pop", "dnb", "prog_house" }),
            new("circle_fifths", new[] { "ii", "V", "I", "IV", "bVII", "III7", "vi", "VI" },        new[] { "lofi", "pop", "dnb" }),
            new("baroque_minor", new[] { "vi", "ii", "V", "I", "IV", "viidim", "III", "vi" },       new[] { "pop", "prog_house", "halftime" }),
            new("la_folia",      new[] { "vi", "III7", "vi", "V", "I", "V", "vi", "III7" },         new[] { "pop", "halftime", "dembow" }),
            new("andalusian",    new[] { "vi", "V", "IV", "III" },                                  new[] { "dembow", "halftime", "bass_house", "pop" }),
            new("passamezzo",    new[] { "I", "IV", "I", "V", "I", "IV", "V", "I" },                new[] { "pop" }),
            new("classical_dim", new[] { "I", "IV", "#ivdim7", "V", "vi", "ii", "V7", "I" },        new[] { "pop", "lofi" }),
            new("deceptive_cad", new[] { "I", "ii", "V7", "vi", "IV", "#ivdim7", "V7", "I" },       new[] { "pop", "prog_house" }),
            new("romantic_mix",  new[] { "I", "iii", "IV", "iv", "I", "II7", "Vsus4", "V7" },       new[] { "pop", "lofi", "prog_house" }),

            // Jazz / Soul
            new("autumn_leaves", new[] { "ii7", "V7", "Imaj7", "IVmaj7", "viidim", "III7", "vi7", "VI7" }, new[] { "lofi", "amapiano", "garage", "dnb" }),
            new("rhythm_turn",   new[] { "Imaj7", "VI7", "ii7", "V7", "iii7", "VI7", "ii9", "V7" },        new[] { "lofi", "garage" }),
            new("tritone_jazz",  new[] { "Imaj7", "VI7", "ii9", "bII7", "Imaj7", "iv7", "ii7", "bII7" },   new[] { "lofi", "amapiano", "garage" }),
            new("backdoor_jazz", new[] { "Imaj7", "IVmaj7", "iv7", "bVII", "Imaj7", "VI7", "ii7", "V7" },  new[] { "lofi", "amapiano", "garage", "dnb" }),
        };

        static readonly Dictionary<string, string[]> MarkovNext = new(StringComparer.Ordinal)
        {
            ["I"]       = new[] { "ii7", "iii7", "IV", "IVmaj7", "V", "vi7", "VI7", "III7", "bVII", "bVImaj7", "iv", "bIII" },
            ["Imaj7"]   = new[] { "ii7", "iii7", "IVmaj7", "V7", "vi7", "VI7", "III7", "bVImaj7", "iv7", "bVII" },
            ["Iadd9"]   = new[] { "ii7", "iii7", "IVmaj7", "V", "Vsus4", "vi7", "bVII", "iv", "bVImaj7" },
            ["Isus2"]   = new[] { "IVmaj7", "V", "vi7", "ii7", "iii7", "bVII" },

            ["ii"]      = new[] { "V", "V7", "Vsus4", "bII7", "IV", "iii", "vi7" },
            ["ii7"]     = new[] { "V7", "Vsus4", "bII7", "IVmaj7", "iii7", "vi7", "bVII", "II7" },
            ["ii9"]     = new[] { "V7", "bII7", "iii7", "IVmaj7", "vi7" },

            ["iii"]     = new[] { "vi", "vi7", "IV", "ii", "bIII", "VI7" },
            ["iii7"]    = new[] { "vi7", "IVmaj7", "ii7", "VI7", "bIII", "iv7", "bVImaj7" },

            ["IV"]      = new[] { "V", "V7", "Vsus4", "I", "Iadd9", "ii7", "iii7", "vi7", "iv", "bVII", "II7", "#ivdim7" },
            ["IVmaj7"]  = new[] { "V7", "Vsus4", "iii7", "ii7", "vi7", "Imaj7", "iv7", "bVII", "II7", "bII7", "#ivdim7" },

            ["V"]       = new[] { "I", "Iadd9", "Imaj7", "vi", "vi7", "IV", "iii7", "bVImaj7" },
            ["V7"]      = new[] { "I", "Imaj7", "Iadd9", "vi7", "IVmaj7", "iii7", "bVImaj7" },
            ["Vsus4"]   = new[] { "V7", "I", "Iadd9", "vi7", "IVmaj7", "bVII" },
            ["viidim"]  = new[] { "I", "Imaj7", "Iadd9", "iii7", "vi7" },

            ["vi"]      = new[] { "IV", "ii", "ii7", "V", "iii", "bVImaj7", "bVII", "II7" },
            ["vi7"]     = new[] { "IVmaj7", "ii7", "ii9", "V7", "iii7", "II7", "bVImaj7", "bVII", "iv7" },

            ["iv"]      = new[] { "I", "Iadd9", "Imaj7", "V7", "bVII", "ii7" },
            ["iv7"]     = new[] { "Imaj7", "Iadd9", "V7", "bVII", "bII7", "iii7" },
            ["bIII"]    = new[] { "bVII", "IV", "bVImaj7", "ii7", "V7" },
            ["bVImaj7"] = new[] { "bVII", "V7", "iv7", "I", "Imaj7", "bIII" },
            ["bVII"]    = new[] { "I", "Iadd9", "IV", "bVImaj7", "V7", "vi7" },
            ["VI7"]     = new[] { "ii7", "ii9", "ii", "IVmaj7", "bII7" },
            ["II7"]     = new[] { "V7", "Vsus4", "ii7", "bII7" },
            ["III7"]    = new[] { "vi7", "vi", "IVmaj7", "bVImaj7" },
            ["III"]     = new[] { "vi", "vi7", "IV" },
            ["VI"]      = new[] { "ii", "ii7", "V" },
            ["#ivdim7"] = new[] { "V", "V7", "Vsus4", "Iadd9" },
            ["bII7"]    = new[] { "Imaj7", "I", "Iadd9", "vi7", "IVmaj7" },
        };

        static readonly GrooveDef[] Grooves =
        {
            new("chill_lofi",   "Lo-Fi Sway",     false, 0.14f,
                new[] { 0, 10 },           new[] { 4, 12 },       new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 14 }),
            new("pop_backbeat", "Pop Backbeat",   false, 0.0f,
                new[] { 0, 6, 8 },         new[] { 4, 12 },       new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 6 }),
            new("edm_4otfloor", "Auvora 4-Floor", false, 0.0f,
                new[] { 0, 4, 8, 12 },     new[] { 4, 12 },       new[] { 0, 4, 8, 12 },               new[] { 2, 6, 10, 14 }),
            new("adv_synco",    "Syncopated",     true,  0.06f,
                new[] { 0, 3, 6, 10 },     new[] { 4, 12, 15 },   new[] { 0, 2, 3, 6, 8, 10, 12, 14 }, new[] { 10 }),
            new("adv_break",    "Breakbeat",      true,  0.0f,
                new[] { 0, 10 },           new[] { 4, 7, 12, 15 },new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 2, 10 }),
            new("adv_halftime", "Halftime Bounce",true,  0.08f,
                new[] { 0, 6, 14 },        new[] { 8 },           new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 12 }),
            // Moombah/reggaeton dembow: four-floor kick under the 3-3-2 snare figure
            new("dembow",       "Dembow Bounce",  false, 0.04f,
                new[] { 0, 4, 8, 12 },     new[] { 3, 6, 11, 14 },new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 10 }),
            // Afro-house/afrobeats: off-centre kick, rim backbeat, swung 16th shaker-hats
            new("afro_swing",   "Afro Swing",     false, 0.16f,
                new[] { 0, 10 },        new[] { 3, 6, 12 },       new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { 14 }),
            // Liquid / future-bass halftime: big snare on 3, rolling 16th hats
            new("liquid_half",  "Liquid Halftime",false, 0.05f,
                new[] { 0, 3, 10 },        new[] { 8 },           new[] { 0, 2, 3, 4, 6, 8, 10, 11, 12, 14 }, new[] { 6, 14 },
                ClapBackbeat: true, SnareVerbMult: 2.3f, ClapThrowDelay: 0.48f),

            // Liquid Riddim: kick on 1 & 3, big reverberant clap on 3, dub-throw delay every 2nd bar
            new("riddim_liquid", "Liquid Riddim", false, 0.04f,
                new[] { 0, 8 },            new[] { 8 },           new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 4, 12 },
                ClapBackbeat: true, SnareVerbMult: 2.3f, ClapThrowDelay: 0.48f, ThrowEveryBars: 2),

            // Liquid DnB: fast 2-step kick, crisp snare, rolling 16th hats
            new("dnb_liquid",    "Liquid DnB",    false, 0.0f,
                new[] { 0, 10 },           new[] { 4, 12 },       new[] { 0, 2, 3, 4, 6, 8, 10, 11, 12, 14, 15 }, new[] { 6, 14 },
                SnareVerbMult: 0.9f),

            // UK Garage / 2-Step: heavy swing, skippy kick, dub-thrown rim/claps on bar 4
            new("ukg_2step",     "UKG 2-Step",    true,  0.22f,
                new[] { 0, 7, 10 },        new[] { 4, 12 },       new[] { 0, 2, 3, 6, 8, 10, 11, 14 }, new[] { 2, 6, 10, 14 },
                ClapBackbeat: true, SnareVerbMult: 1.4f, ClapThrowDelay: 0.35f, ThrowEveryBars: 4),

            // Hardstyle / Electro 4-Floor: pounding kicks + big stadium clap on 2 & 4
            new("hard_4floor",   "Festival 4-Floor", true, 0.0f,
                new[] { 0, 4, 8, 12 },     new[] { 4, 12 },       new[] { 0, 4, 8, 12 },               new[] { 2, 6, 10, 14 },
                ClapBackbeat: true, SnareVerbMult: 2.0f, ClapThrowDelay: 0.28f, ThrowEveryBars: 4),

            // Bass house: four-floor, swung 16th tops, offbeat open hat, dry clap with a short throw
            new("bass_house",    "Bass House",    false, 0.10f,
                new[] { 0, 4, 8, 12 },     new[] { 4, 12 },       new[] { 0, 2, 3, 4, 6, 8, 10, 11, 12, 14 }, new[] { 2, 6, 10, 14 },
                ClapBackbeat: true, SnareVerbMult: 0.8f, ClapThrowDelay: 0.22f, ThrowEveryBars: 4),

            // Progressive house: straight four-floor, rolling 16th hats, offbeat opens, wide clap
            new("prog_house",    "Progressive House", false, 0.0f,
                new[] { 0, 4, 8, 12 },     new[] { 4, 12 },       new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { 2, 6, 10, 14 },
                ClapBackbeat: true, SnareVerbMult: 1.5f),

            // Amapiano: soft four-floor kick, syncopated rimshots, swung 16th shakers & congas
            new("amapiano",      "Amapiano",      false, 0.14f,
                new[] { 0, 4, 8, 12 },     new[] { 0, 3, 6, 10, 13 }, new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 14 },
                SnareVerbMult: 1.1f),

            // ---- Genre expansion: each one has its own kit, feel, bassline, harmony profile and palette pool ----

            // Boom-bap: dusty kick on 1, the "a" of 2 and the & of 3, dry cracking snare, lazy swung 8th hats
            new("boom_bap",      "Boom-Bap",      false, 0.20f,
                new[] { 0, 7, 10 },        new[] { 4, 12 },       new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 10 },
                SnareVerbMult: 0.55f),

            // Neo-soul / R&B: behind-the-beat snare, kick answering on the "e" of 3, ghost notes in between
            new("neo_soul",      "Neo-Soul Pocket", false, 0.12f,
                new[] { 0, 6, 9 },         new[] { 4, 12 },       new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 14 },
                SnareVerbMult: 0.9f),

            // Bossa nova: surdo kick on 1 and 3 with the eighth pickups, cross-stick bossa clave, straight brushes
            new("bossa_nova",    "Bossa Nova",    false, 0.0f,
                new[] { 0, 3, 4, 7, 8, 11, 12, 15 },     new[] { 0, 3, 6, 10, 13 }, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { 12 },
                SnareVerbMult: 0.7f),

            // Indie / bedroom pop: soft kick on 1, 3 and the & of 3, roomy backbeat, gently swung 8ths
            new("bedroom_pop",   "Bedroom Pop",   false, 0.06f,
                new[] { 0, 8, 10 },        new[] { 4, 12 },       new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 6 },
                SnareVerbMult: 1.4f),

            // Hardstyle: distorted four-floor kick, offbeat reverse bass, big clap, offbeat open hats
            new("hardstyle",     "Hardstyle",     true,  0.0f,
                new[] { 0, 4, 8, 12 },     new[] { 4, 12 },       new[] { 0, 4, 8, 12 },               new[] { 2, 6, 10, 14 },
                ClapBackbeat: true, SnareVerbMult: 2.2f, ClapThrowDelay: 0.25f, ThrowEveryBars: 4),

            // Deep dubstep: one kick, one heavy snare on 3, sparse shuffled hats, dub delay on the snare
            new("deep_dubstep",  "Deep Dubstep",  false, 0.10f,
                new[] { 0, 14 },           new[] { 8 },           new[] { 2, 6, 7, 10, 14 },           new[] { 12 },
                SnareVerbMult: 1.9f),

            // Afrobeats: kick on 1, & of 3 and "e" of 4, clap backbeat, swung shakers with talking congas
            new("afrobeats",     "Afrobeats",     false, 0.10f,
                new[] { 0, 4, 8, 12 },       new[] { 3, 6, 7, 10, 12 },       new[] { 0, 2, 3, 4, 6, 8, 10, 11, 12, 14 }, new[] { 6, 14 },
                SnareVerbMult: 1.0f),

            // Ambient / cinematic: heartbeat kick, a single brushed hit on 3, almost no tops
            new("ambient_cinematic", "Ambient Cinematic", false, 0.0f,
                new[] { 0 },               new[] { 8 },           new[] { 0, 8 },                      new[] { 12 },
                SnareVerbMult: 1.8f),

            // Funk / pocket groove: tight 16th hats, syncopated kick, ghosted snare between the backbeats
            new("funk_pocket",   "Funk Pocket",   true,  0.05f,
                new[] { 0, 3, 10 },        new[] { 4, 12 },       new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { 14 },
                SnareVerbMult: 0.7f),

            // Chill UKG: shuffled two-step with rimshots instead of claps, soft subs and shakers
            new("chill_ukg",     "Chill Garage",  false, 0.20f,
                new[] { 0, 9 },            new[] { 4, 12 },       new[] { 2, 3, 6, 10, 11, 14 },        new[] { 6, 14 },
                SnareVerbMult: 1.2f),

            // ---- Two-bar half-time patterns (bar 2 answers bar 1, the snare stays on beat 3) ----

            // Dubstep: kicks on 1 and the & of 4 in bar 1, a single kick on 2 in bar 2
            new("dubstep_2bar",  "Dubstep Halftime", false, 0.10f,
                new[] { 0, 14 },           new[] { 8 },           new[] { 2, 6, 7, 10, 14 },           new[] { 12 },
                SnareVerbMult: 1.9f, StyleOverride: "deep_dubstep",
                Kick16B: new[] { 4 }),

            // Trap: rolling 16th hats over a sparse, syncopated 808 kick that changes shape in bar 2
            new("trap_half",     "Trap Halftime", false, 0.0f,
                new[] { 0, 11 },           new[] { 8 },           new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { 12 },
                ClapBackbeat: true, SnareVerbMult: 1.2f, StyleOverride: "adv_halftime",
                Kick16B: new[] { 0, 3, 10, 14 }),

            // Future bass: bouncy kick on 1 and the "a" of 1, answered by a pushed kick pair in bar 2
            new("future_bass",   "Future Bass",   false, 0.04f,
                new[] { 0, 3, 10 },        new[] { 8 },           new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 6, 14 },
                ClapBackbeat: true, SnareVerbMult: 2.0f, ClapThrowDelay: 0.40f, StyleOverride: "liquid_half",
                Kick16B: new[] { 0, 6, 11, 14 }),

            // Halftime roller: the halftime bounce, with a busier kick in the answering bar and a late snare pickup
            new("halftime_2bar", "Halftime Roller", true, 0.08f,
                new[] { 0, 6, 14 },        new[] { 8 },           new[] { 0, 2, 4, 6, 8, 10, 12, 14 }, new[] { 12 },
                StyleOverride: "adv_halftime",
                Kick16B: new[] { 0, 3, 10 }, Snare16B: new[] { 8, 15 }),
        };

        /// <summary>
        /// Broad feel families. The backing picks a family first (evenly among those that fit the tempo), then a
        /// genre inside it, so families with many genres (four-on-the-floor) don't crowd out the others.
        /// </summary>
        static string GrooveFamily(GrooveDef g) => GrooveStyleId(g) switch
        {
            "afrobeats" or "afro_swing" or "amapiano" or "dembow"                                => "afro",
            "adv_halftime" or "liquid_half" or "riddim_liquid" or "deep_dubstep"                 => "halftime",
            "edm_4otfloor" or "hard_4floor" or "bass_house" or "prog_house" or "hardstyle"       => "four_floor",
            "ukg_2step" or "chill_ukg" or "adv_synco" or "adv_break" or "dnb_liquid" or "funk_pocket" => "syncopated",
            _                                                                                    => "band",
        };

        /// <summary>The newer genre grooves pick from a curated palette list so every instrument fits the style.</summary>
        static readonly Dictionary<string, string[]> GenrePalettes = new(StringComparer.Ordinal)
        {
            ["boom_bap"]          = new[] { "boom_bap_dust", "lofi_tape", "fm_rhodes", "felt_piano", "wurli_soul", "flugel_dusk", "gospel_organ" },
            ["neo_soul"]          = new[] { "fm_rhodes", "wurli_soul", "gospel_organ", "choir_gospel", "flugel_dusk", "lofi_tape", "nylon_groove" },
            ["bossa_nova"]        = new[] { "bossa_nylon", "nylon_groove", "felt_piano", "fm_rhodes", "flugel_dusk", "wurli_soul" },
            ["bedroom_pop"]       = new[] { "indie_bedroom", "tape_analog", "guitar_arp", "glass_keys", "kalimba_dream", "lofi_tape", "chill_pad" },
            ["hardstyle"]         = new[] { "hardstyle_lead", "edm_saw", "big_room", "synth_brass" },
            ["deep_dubstep"]      = new[] { "deep_dub", "dubrath_reese", "deep_wobble", "dubrath_wub", "liquid_wub" },
            ["afrobeats"]         = new[] { "afro_highlife", "steel_pan", "amapiano_log", "island_skank", "fm_marimba", "kalimba_dream", "guitar_arp" },
            ["ambient_cinematic"] = new[] { "ambient_felt", "ambient_strings", "felt_piano", "string_ensemble", "music_box", "choir_gospel", "chill_pad", "flugel_dusk" },
            ["funk_pocket"]       = new[] { "finger_funk", "funk_keys", "wurli_soul", "gospel_organ", "fm_rhodes" },
            ["chill_ukg"]         = new[] { "fm_rhodes", "wurli_soul", "deep_wobble", "pulse_wub", "tape_analog", "chill_pad", "shimmer_auv" },
        };

        /// <summary>Grooves with a live / acoustic identity. Harsh club basses are kept out of these.</summary>
        static bool IsAcousticGroove(string gStyle) => gStyle is "chill_lofi" or "boom_bap" or "neo_soul"
            or "bossa_nova" or "bedroom_pop" or "ambient_cinematic" or "funk_pocket";

        /// <summary>Palette-to-groove coherence check used for the older grooves (the new ones use GenrePalettes).</summary>
        static bool PaletteFitsGroove(PaletteDef p, string gStyle)
        {
            if (GenrePalettes.TryGetValue(gStyle, out var list)) return Array.IndexOf(list, p.Id) >= 0;
            if (IsAcousticGroove(gStyle))
                return p.BassType is not ("Reese" or "GrowlWub" or "Acid303" or "AggroReese" or "GritSustain" or "DonkFM" or "WonkBass" or "OctSaw" or "PluckSaw" or "RollingBass" or "HouseBass")
                    && p.PadType is not ("Supersaw" or "VoxChop" or "ChipArp");
            return true;
        }

        // 16 Distinct Synth + Comping + FX Rigs
        static readonly PaletteDef[] Palettes =
        {
            // Warm / Acoustic / Mbelumi
            new("fm_rhodes",     "Neo-Soul Rhodes",    false, "TriSub",       "Rhodes",       0.14f, "NeoSoul",      0.14f, 0.28f, 0.24f),
            new("felt_piano",    "Intimate Felt Piano",false, "AcousticBass", "FeltPiano",    0.08f, "StrumHold",    0.10f, 0.38f, 0.08f),
            new("nylon_groove",  "Acoustic Pluck",     false, "AcousticBass", "PluckGuitar",  0.10f, "NeoSoul",      0.18f, 0.30f, 0.12f),
            new("gospel_organ",  "Mbelumi Drawbars",   false, "FunkFM",       "DrawbarOrgan", 0.12f, "NeoSoul",      0.08f, 0.26f, 0.20f),
            new("lofi_tape",     "Lo-Fi Tape Keys",    false, "WarmSub",      "TapeKeys",     0.10f, "StrumHold",    0.16f, 0.34f, 0.30f),
            new("chill_pad",     "Dreamy Glass Pad",   false, "WarmSub",      "WarmPad",      0.30f, "StrumHold",    0.24f, 0.42f, 0.34f),
            new("amapiano_log", "Amapiano Log & Rhodes", false, "LogDrum",    "Rhodes",       0.20f, "NeoSoul",      0.16f, 0.30f, 0.24f),

            // Groove / Melodic / Pop
            new("fm_marimba",    "FM Marimba Pluck",   false, "FunkFM",       "Marimba",      0.18f, "BrokenArp",    0.34f, 0.22f, 0.10f),
            new("guitar_arp",    "Fingerpicked Arp",   false, "AcousticBass", "PluckGuitar",  0.12f, "BrokenArp",    0.24f, 0.28f, 0.10f),
            new("funk_keys",     "Funk Clav & Slap",   true,  "FunkFM",       "FMKeys",       0.12f, "SyncStabs",    0.18f, 0.18f, 0.14f),

            // Electronic / Auvora / Dubrath / Arcavon
            new("edm_saw",       "Auvora Supersaw",    false, "PluckSaw",     "Supersaw",     0.72f, "SidechainPad", 0.18f, 0.30f, 0.18f),
            new("synth_brass",   "Synthwave Brass",    false, "OctSaw",       "SynthBrass",   0.54f, "HouseStabs",   0.24f, 0.30f, 0.26f),
            new("shimmer_auv",   "Auvora Shimmer Pad", false, "WarmSub",      "ShimmerPad",   0.52f, "SidechainPad", 0.28f, 0.46f, 0.32f),
            new("acid_drive",    "Dubrath Acid Stabs", true,  "Acid303",      "PluckChords",  0.64f, "HouseStabs",   0.28f, 0.24f, 0.16f),
            new("dubrath_reese", "Dubrath Reese",      true,  "Reese",        "DarkPad",      0.58f, "SidechainPad", 0.22f, 0.36f, 0.22f),
            new("vital_morph",   "Wavetable Morph",    true,  "Acid303",      "VitalWT",      0.50f, "HouseStabs",   0.24f, 0.30f, 0.22f),
            new("adv_chip",      "Arcavon Pulse",      true,  "Square",       "ChipArp",      0.18f, "BrokenArp",    0.22f, 0.14f, 0.00f),

            // Festival / future EDM rigs
            new("future_bass",   "Future Bass Chops",  false, "PluckSaw",     "Supersaw",     0.78f, "FutureChops",  0.22f, 0.32f, 0.16f),
            new("liquid_riddim", "Liquid Riddim",      false, "Reese",        "ShimmerPad",   0.66f, "SidechainPad", 0.26f, 0.44f, 0.24f),
            new("big_room",      "Big Room Stabs",     false, "OctSaw",       "Supersaw",     0.70f, "HouseStabs",   0.20f, 0.30f, 0.14f),

            // Unobtrusive liquid wobble rigs
            new("liquid_wub",    "Liquid Riddim Wub",  false, "LiquidWub",    "ShimmerPad",   0.62f, "SidechainPad", 0.24f, 0.42f, 0.22f),
            new("deep_wobble",   "Deep Sub Wobble",    false, "DeepWobble",   "WarmPad",      0.45f, "StrumHold",    0.22f, 0.36f, 0.24f),
            new("pulse_wub",     "Melodic Bounce Wub", false, "PulseWub",     "Rhodes",       0.50f, "NeoSoul",      0.20f, 0.30f, 0.20f),

            // More intrusive riddim / dubstep growl rig
            new("dubrath_wub",   "Dubrath Growl Wub",  true,  "GrowlWub",     "DarkPad",      0.66f, "SidechainPad", 0.22f, 0.34f, 0.16f),

            // House family
            new("bass_house",    "Bass House Organ",   false, "HouseBass",    "OrganStab",    0.50f, "OffbeatStabs", 0.16f, 0.22f, 0.10f),
            new("prog_house",    "Progressive Saws",   false, "RollingBass",  "Supersaw",     0.74f, "SidechainPad", 0.26f, 0.36f, 0.16f),
            new("future_vox",    "Vocal Chop Future",  false, "PluckSaw",     "VoxChop",      0.62f, "FutureChops",  0.26f, 0.34f, 0.14f),

            // Expanded Bass House rigs
            new("bh_grit_sustain", "Bass House Grit",   true,  "GritSustain", "DarkPad",      0.74f, "SidechainPad", 0.16f, 0.24f, 0.14f),
            new("bh_wonk",         "Bass House Wonk",   true,  "WonkBass",    "OrganStab",    0.58f, "OffbeatStabs", 0.18f, 0.22f, 0.12f),
            new("bh_aggro_reese",  "Aggro House Reese", true,  "AggroReese",  "PluckChords",  0.76f, "HouseStabs",   0.18f, 0.28f, 0.18f),
            new("bh_donk",         "UK Bassline Donk",  false, "DonkFM",      "VoxChop",      0.56f, "OffbeatStabs", 0.20f, 0.24f, 0.12f),

            // Expanded acoustic / melodic rigs built on the newer instrument voices
            new("glass_keys",      "Glass Bell Keys",   false, "WarmSub",      "GlassBell",     0.10f, "NeoSoul",      0.20f, 0.34f, 0.22f),
            new("string_ensemble", "String Ensemble",   false, "AcousticBass", "StringEnsemble",0.06f, "StrumHold",    0.12f, 0.30f, 0.16f),
            new("choir_gospel",    "Gospel Choir",      false, "TriSub",       "ChoirAah",      0.08f, "HalfTimeComp", 0.14f, 0.40f, 0.20f),
            new("steel_pan",       "Steel Pan Groove",  false, "LogDrum",      "SteelDrum",     0.14f, "TresilloComp", 0.22f, 0.26f, 0.12f),
            new("kalimba_dream",   "Kalimba Dreams",    false, "WarmSub",      "Kalimba",       0.08f, "BrokenArp",    0.26f, 0.32f, 0.14f),
            new("music_box",       "Music Box Celesta", false, "AcousticBass", "MusicBox",      0.06f, "StrumHold",    0.18f, 0.34f, 0.10f),
            new("pizz_pop",        "Pizzicato Pop",     false, "FingerBass",   "PizzStrings",   0.08f, "SyncStabs",    0.14f, 0.22f, 0.10f),
            new("island_skank",    "Island Skank",      false, "FingerBass",   "OrganStab",     0.10f, "OffbeatStabs", 0.16f, 0.24f, 0.12f),
            new("finger_funk",     "Fingerstyle Funk",  true,  "FingerBass",   "FMKeys",        0.10f, "SyncStabs",    0.16f, 0.20f, 0.12f),

            // Warm, human-sounding rigs (no EDM treatment)
            new("wurli_soul",      "Wurlitzer Soul",    false, "FingerBass",   "Wurli",         0.10f, "NeoSoul",      0.16f, 0.30f, 0.14f),
            new("flugel_dusk",     "Muted Flugel Dusk", false, "AcousticBass", "Flugel",        0.06f, "HalfTimeComp", 0.12f, 0.42f, 0.10f),
            new("tape_analog",     "Analog Tape Synth", false, "WarmSub",      "TapeSynth",     0.16f, "StrumHold",    0.18f, 0.34f, 0.26f),

            // Genre-expansion rigs (one coherent instrument family each)
            new("boom_bap_dust",   "Dusty Boom-Bap Keys", false, "AcousticBass", "TapeKeys",     0.06f, "ChopComp",     0.12f, 0.20f, 0.20f),
            new("bossa_nylon",     "Bossa Nylon & Upright", false, "AcousticBass", "PluckGuitar", 0.00f, "BossaComp",    0.08f, 0.30f, 0.06f),
            new("indie_bedroom",   "Bedroom Chorus Guitar", false, "FingerBass", "PluckGuitar",   0.00f, "BedroomStrum", 0.20f, 0.32f, 0.34f),
            new("afro_highlife",   "Highlife Guitar",   false, "FingerBass",   "PluckGuitar",   0.00f, "HighlifeComp", 0.14f, 0.24f, 0.08f),
            new("ambient_felt",    "Cinematic Felt Piano", false, "WarmSub",   "FeltPiano",     0.00f, "AmbientSwell", 0.24f, 0.56f, 0.06f),
            new("ambient_strings", "Cinematic Strings", false, "WarmSub",      "StringEnsemble",0.00f, "AmbientSwell", 0.14f, 0.56f, 0.10f),
            new("hardstyle_lead",  "Hardstyle Supersaw", true, "OctSaw",       "Supersaw",      0.72f, "SidechainPad", 0.20f, 0.36f, 0.16f),
            new("deep_dub",        "Deep Dub Sub",      false, "WarmSub",      "DarkPad",       0.30f, "HalfTimeComp", 0.34f, 0.40f, 0.10f),
        };

        /// <summary>Palettes that get the full EDM treatment (sub layer, arps, risers, impacts).</summary>
        static bool IsElectronicPalette(PaletteDef p) =>
            p.PadType is "Supersaw" or "SynthBrass" or "ShimmerPad" or "PluckChords" or "DarkPad" or "VitalWT" or "ChipArp" or "MultiSample"
            || p.PadType is "ProgPluck" or "VoxChop"
            // Mallets, bells, pizzicato strings, organ and choir are acoustic voices: they never trigger risers,
            // impacts, trance arps or heavy pumping on their own. House organ rigs still qualify via their bass.
            || p.BassType is "PluckSaw" or "OctSaw" or "Reese" or "Acid303" or "LiquidWub" or "DeepWobble" or "PulseWub" or "GrowlWub"
                          or "HouseBass" or "RollingBass" or "GritSustain" or "WonkBass" or "AggroReese" or "DonkFM";

        static int TempoBandFor(int bpm) => bpm < 75 ? 0 : bpm < 105 ? 1 : bpm < 130 ? 2 : 3;

        record GenreHarmonyProfile(
            string[] PreferredFlavors,
            double HoldChordChance,  // Chance a bar stays on the previous chord (vamp feel)
            int MaxConsecutiveHolds, // Caps how many bars in a row can hold the same chord
            double CadenceChance,    // How strongly bars 3 & 7 pull to a dominant cadence
            double SplitBarChance,   // How often cadence bars split on beat 3 or 4
            bool MinorCenter);       // Biases bar 1 toward vi/vi7 instead of I/Imaj7

        static GenreHarmonyProfile HarmonyFor(GrooveDef g, DrumKit kit) => GrooveStyleId(g) switch
        {
            "bass_house" => new(new[] { "aeolian_drift", "modal_color" }, HoldChordChance: 0.58, MaxConsecutiveHolds: 3, CadenceChance: 0.25, SplitBarChance: 0.08, MinorCenter: true),
            "riddim_liquid" or "liquid_half" or "adv_halftime"
                         => new(new[] { "aeolian_drift", "modal_color" }, HoldChordChance: 0.40, MaxConsecutiveHolds: 2, CadenceChance: 0.42, SplitBarChance: 0.18, MinorCenter: true),
            "amapiano" or "afro_swing"
                         => new(new[] { "jazz_pull", "aeolian_drift" },   HoldChordChance: 0.42, MaxConsecutiveHolds: 2, CadenceChance: 0.45, SplitBarChance: 0.25, MinorCenter: true),
            "ukg_2step"  => new(new[] { "jazz_pull", "modal_color" },     HoldChordChance: 0.25, MaxConsecutiveHolds: 2, CadenceChance: 0.55, SplitBarChance: 0.35, MinorCenter: true),
            "dnb_liquid" => new(new[] { "aeolian_drift", "diatonic_rich" }, HoldChordChance: 0.30, MaxConsecutiveHolds: 2, CadenceChance: 0.55, SplitBarChance: 0.20, MinorCenter: true),
            "dembow"     => new(new[] { "aeolian_drift", "modal_color" }, HoldChordChance: 0.35, MaxConsecutiveHolds: 2, CadenceChance: 0.50, SplitBarChance: 0.15, MinorCenter: true),
            "chill_lofi" => new(new[] { "jazz_pull", "modal_color" },     HoldChordChance: 0.10, MaxConsecutiveHolds: 1, CadenceChance: 0.65, SplitBarChance: 0.52, MinorCenter: false),
            "prog_house" or "edm_4otfloor" or "hard_4floor"
                         => new(new[] { "diatonic_rich", "aeolian_drift" }, HoldChordChance: 0.15, MaxConsecutiveHolds: 1, CadenceChance: 0.68, SplitBarChance: 0.25, MinorCenter: false),
            "boom_bap"   => new(new[] { "jazz_pull", "modal_color" },     HoldChordChance: 0.35, MaxConsecutiveHolds: 2, CadenceChance: 0.45, SplitBarChance: 0.15, MinorCenter: true),
            "neo_soul"   => new(new[] { "jazz_pull", "diatonic_rich" },   HoldChordChance: 0.15, MaxConsecutiveHolds: 1, CadenceChance: 0.60, SplitBarChance: 0.40, MinorCenter: false),
            "bossa_nova" => new(new[] { "jazz_pull", "diatonic_rich" },   HoldChordChance: 0.05, MaxConsecutiveHolds: 1, CadenceChance: 0.75, SplitBarChance: 0.45, MinorCenter: false),
            "bedroom_pop"=> new(new[] { "diatonic_rich", "modal_color" }, HoldChordChance: 0.20, MaxConsecutiveHolds: 1, CadenceChance: 0.50, SplitBarChance: 0.12, MinorCenter: false),
            "hardstyle"  => new(new[] { "aeolian_drift", "diatonic_rich" }, HoldChordChance: 0.10, MaxConsecutiveHolds: 1, CadenceChance: 0.62, SplitBarChance: 0.12, MinorCenter: true),
            "deep_dubstep" => new(new[] { "aeolian_drift", "modal_color" }, HoldChordChance: 0.60, MaxConsecutiveHolds: 3, CadenceChance: 0.20, SplitBarChance: 0.05, MinorCenter: true),
            "afrobeats"  => new(new[] { "diatonic_rich", "jazz_pull" },   HoldChordChance: 0.40, MaxConsecutiveHolds: 2, CadenceChance: 0.40, SplitBarChance: 0.18, MinorCenter: false),
            "ambient_cinematic" => new(new[] { "modal_color", "diatonic_rich" }, HoldChordChance: 0.45, MaxConsecutiveHolds: 2, CadenceChance: 0.30, SplitBarChance: 0.05, MinorCenter: false),
            "funk_pocket"=> new(new[] { "modal_color", "jazz_pull" },     HoldChordChance: 0.55, MaxConsecutiveHolds: 3, CadenceChance: 0.30, SplitBarChance: 0.15, MinorCenter: true),
            "chill_ukg"  => new(new[] { "jazz_pull", "modal_color" },     HoldChordChance: 0.25, MaxConsecutiveHolds: 2, CadenceChance: 0.55, SplitBarChance: 0.30, MinorCenter: true),
            _            => new(new[] { "diatonic_rich", "modal_color" }, HoldChordChance: 0.00, MaxConsecutiveHolds: 0, CadenceChance: 0.72, SplitBarChance: 0.48, MinorCenter: false),
        };

        static void ApplyChordAnticipations(BarHarmonicSlot[] slots, GrooveDef groove, bool allowPush, Random rng)
        {
            if (!allowPush) return;

            // Genre-appropriate push rate: soulful/syncopated grooves push more often than straight classical/four-floor
            double pushChance = GrooveStyleId(groove) switch
            {
                "afro_swing" or "amapiano" or "ukg_2step" or "dembow" => 0.38,
                "neo_soul" or "afrobeats" or "chill_ukg"              => 0.36,
                "boom_bap" or "bossa_nova" or "funk_pocket"           => 0.30,
                "hardstyle" or "deep_dubstep"                         => 0.10,
                "ambient_cinematic"                                   => 0.06,
                "chill_lofi" or "adv_synco" or "adv_break"            => 0.32,
                "pop_backbeat" or "liquid_half" or "riddim_liquid"    => 0.25,
                "prog_house" or "edm_4otfloor" or "dnb_liquid"        => 0.20,
                "bass_house" or "hard_4floor"                         => 0.14,
                _                                                     => 0.22,
            };

            // Track-level variety: ~35% of tracks stay completely straight on beat 1
            if (rng.NextDouble() < 0.35) return;

            for (int b = 1; b < slots.Length; b++)
            {
                if (b == 4) continue; // Keep the bar-5 drop landing squarely on beat 1
                var prev = slots[b - 1];
                var cur = slots[b];

                // Only anticipate when the chord actually changes and the previous bar has no mid-bar pickup
                if (prev.Pickup != null || prev.Main.Id == cur.Main.Id) continue;

                if (rng.NextDouble() < pushChance)
                {
                    // Pushes land only on the & of 4 (3.5) or the "a" of 4 (3.75), never earlier in the bar
                    double beat = groove.Swing > 0.08f && rng.NextDouble() < 0.28 ? 3.75 : 3.5;
                    slots[b - 1] = prev with { Pickup = cur.Main, PickupBeat = beat, IsAnticipation = true };
                }
            }
        }

        static void ApplyPassingChords(BarHarmonicSlot[] slots, GrooveDef groove, bool allowPassing, Random rng)
        {
            if (!allowPassing) return;

            double chance = GrooveStyleId(groove) switch
            {
                "chill_lofi" or "amapiano" or "afro_swing" or "ukg_2step" => 0.24,
                "neo_soul" or "bossa_nova" or "boom_bap" or "chill_ukg"   => 0.24,
                "hardstyle" or "deep_dubstep" or "ambient_cinematic"      => 0.05,
                "pop_backbeat" or "dnb_liquid" or "prog_house"            => 0.20,
                "riddim_liquid" or "liquid_half" or "adv_synco"           => 0.16,
                _                                                         => 0.10,
            };
            bool rich = GrooveStyleId(groove) is "chill_lofi" or "amapiano" or "ukg_2step" or "dnb_liquid" or "neo_soul" or "bossa_nova" or "boom_bap" or "chill_ukg";

            for (int b = 0; b < slots.Length; b++)
            {
                var cur = slots[b];
                if (cur.Pickup != null || cur.Main.Adventurous) continue;
                // Leave phrase endings to the drums and avoid consecutive passing bars.
                if (b % 4 == 3 || (b > 0 && slots[b - 1].IsPassingFill)) continue;

                var next = slots[(b + 1) % slots.Length];
                if (next.Main.Adventurous) continue;
                int curDeg = cur.Main.SemitoneOffset;
                int nextDeg = next.Main.SemitoneOffset;
                int diff = ((nextDeg - curDeg) % 12 + 12) % 12;
                if (diff > 6) diff -= 12;
                if (Math.Abs(diff) is < 3 or > 5) continue; // Only bridge 3rds, 4ths, 5ths

                if (rng.NextDouble() > chance * (b % 2 == 1 ? 1.5 : 0.8)) continue;

                // Pick the diatonic step just before nextDeg (e.g. V -> IV -> iii, I -> V/7 -> vi, vi -> V -> IV)
                int dir = Math.Sign(diff);
                int? passDeg = null;
                for (int step = 1; step < Math.Abs(diff); step++)
                {
                    int deg = ((curDeg + dir * step) % 12 + 12) % 12;
                    if (deg is 0 or 2 or 4 or 5 or 7 or 9 or 11) passDeg = deg;
                }
                if (!passDeg.HasValue) continue;

                var passChord = PassingChordForDegree(passDeg.Value, rich);
                if (passChord == null || passChord.SemitoneOffset == curDeg ||
                    passChord.SemitoneOffset == nextDeg) continue;

                // For degree 11 (V/7, e.g. G/B), override the bass to scale degree 11
                int? bassOver = passDeg.Value == 11 ? 11 : null;
                // Vary where the passing chord lands so mid-bar changes don't always sit on beat 3
                // (The & of 3 was removed: a passing chord there drags the change backwards and blurs the bar.)
                double passBeat = rng.NextDouble() switch
                {
                    < 0.62 => 3.0,
                    < 0.86 => 2.0,
                    _ => 3.5,
                };
                slots[b] = cur with { Pickup = passChord, PickupBeat = passBeat, IsPassingFill = true, BassOffsetOverride = bassOver };
            }
        }

        static (ProgressionDef prog, string flavorId, string harmonyGroup, string chordArmKey, List<string> transitionKeys) GenerateMarkovProgression(
            PracticeSkill skill, GrooveDef groove, Random rng)
        {
            EnsureHarvestedPatternsLoaded();
            string hGroup = HarmonyGroupFor(groove);
            string hCtx = $"g:{hGroup}";
            var kit = KitFor(groove);
            var hProf = HarmonyFor(groove, kit);
            bool allowAdv = skill.Pattern is not (PracticePattern.Landmarks or PracticePattern.Accidentals);
            bool wildcard = rng.NextDouble() < 0.15;

            string gStyle = GrooveStyleId(groove);
            bool PresetMatchesExact(PresetDef p) =>
                p.Genres.Any(tag => tag.Equals(groove.Id, StringComparison.OrdinalIgnoreCase)
                                || tag.Equals(gStyle, StringComparison.OrdinalIgnoreCase));
            bool PresetMatchesGenre(PresetDef p) =>
                PresetMatchesExact(p) ||
                p.Genres.Any(tag => tag.Equals(kit.Id, StringComparison.OrdinalIgnoreCase)
                                || tag.Equals(hGroup, StringComparison.OrdinalIgnoreCase));

            // Chord drills favour progressions that move through more different chords (more to read and play)
            bool chordFocus = skill.Pattern is PracticePattern.TriadZones or PracticePattern.TriadInversions
                                             or PracticePattern.SeventhChordZones or PracticePattern.TwoHandSplit;
            static float VarietyWeight(int distinct) => distinct switch { <= 2 => 0.45f, 3 => 0.85f, 4 => 1.35f, _ => 1.75f };

            bool usePreset = allPresets.Length > 0 &&
                PickBanditArm($"{hCtx}:mode", new[] { "preset", "markov" }, m => m, rng,
                    m => m == "preset" ? 1.55f : 0.85f) == "preset";

            if (usePreset)
            {
                var genrePresets = wildcard ? allPresets : allPresets.Where(PresetMatchesGenre).ToArray();
                if (genrePresets.Length == 0) genrePresets = allPresets;
                var preset = PickBanditArm($"{hCtx}:preset", genrePresets, p => p.Id, rng, p =>
                    (wildcard ? 1.0f : PresetMatchesExact(p) ? 1.85f : 1.0f)
                    * (chordFocus ? VarietyWeight(p.Chords.Distinct().Count()) : 1.0f));

                string presetKey = $"{hCtx}:preset:{preset.Id}";
                var pSlots = new BarHarmonicSlot[8];
                for (int i = 0; i < 8; i++)
                {
                    string id = preset.Chords[i % preset.Chords.Length];
                    pSlots[i] = new BarHarmonicSlot(ChordLib.TryGetValue(id, out var c) ? c : ChordLib["I"]);
                }
                bool allowPushPreset = skill.Pattern is not (PracticePattern.TriadZones
                                                        or PracticePattern.TriadInversions
                                                        or PracticePattern.SeventhChordZones
                                                        or PracticePattern.TwoHandSplit);
                ApplyChordAnticipations(pSlots, groove, allowPushPreset, rng);
                ApplyPassingChords(pSlots, groove, allowPushPreset, rng);
                string pName = string.Join(" - ", preset.Chords.Take(4));
                return (new ProgressionDef($"preset_{preset.Id}", pName, false, pSlots), "preset", hGroup, presetKey, new List<string> { presetKey });
            }

            bool strictTriads = skill.Pattern is PracticePattern.TriadZones or PracticePattern.TriadInversions;
            bool isChordDrill = skill.Pattern is PracticePattern.TriadZones
                                              or PracticePattern.TriadInversions
                                              or PracticePattern.SeventhChordZones;
            bool allowSplitBars = !isChordDrill && skill.Pattern != PracticePattern.TwoHandSplit;

            // 2. Flavor bias
            var flavorPool = allowAdv
                ? new[] { "diatonic_rich", "modal_color", "jazz_pull", "aeolian_drift" }
                : new[] { "diatonic_rich" };
            string flavorId = PickBanditArm($"{hCtx}:flavor", flavorPool, f => f, rng,
                wildcard ? null : f => hProf.PreferredFlavors.Contains(f) ? 1.65f : 0.70f);

            var allowedIds = new HashSet<string>(FlavorChords[flavorId], StringComparer.Ordinal);
            var pool = allowedIds
                .Where(id => ChordLib.ContainsKey(id))
                .Select(id => ChordLib[id])
                .Where(c => (allowAdv || !c.Adventurous) && (!strictTriads || c.PureTriadCore))
                .ToList();
            if (pool.Count == 0) pool.Add(ChordLib["I"]);

            bool InPool(string id) => pool.Any(c => c.Id.Equals(id, StringComparison.Ordinal));
            var usedChords = new HashSet<string>(StringComparer.Ordinal);

            var dominantPulls = pool.Where(c => c.Role == "Dom" || c.Id is "iv" or "iv7").ToList();
            var trueFifths = pool.Where(c => c.SemitoneOffset == 7).ToList();
            var tonics = pool.Where(c => c.SemitoneOffset == 0).ToList();
            if (tonics.Count == 0) tonics.Add(pool[0]);

            ChordStep PickNext(ChordStep prev, Func<ChordStep, float>? bias = null, bool allowLibertyJump = true)
            {
                List<ChordStep> cands;
                if (allowLibertyJump && rng.NextDouble() < 0.12)
                {
                    cands = pool.Where(c => c.Id != prev.Id).ToList();
                }
                else
                {
                    cands = MarkovNext.TryGetValue(prev.Id, out var nextIds)
                        ? nextIds.Where(InPool).Select(id => ChordLib[id]).Where(c => c.Id != prev.Id).ToList()
                        : pool.Where(c => c.Id != prev.Id).ToList();
                }
                if (cands.Count == 0) cands = pool;

                return PickBanditArm($"{hCtx}:move:{prev.Id}", cands, c => c.Id, rng, c =>
                {
                    float w = bias != null ? bias(c) : 1.0f;
                    if (c.SemitoneOffset is not (0 or 5 or 7 or 9)) w *= 1.15f;
                    // Chord drills: lean towards chords the progression hasn't used yet
                    if (chordFocus) w *= usedChords.Contains(c.Id) ? 0.65f : 1.35f;
                    return w;
                });
            }

            var openers = pool.Where(c => c.Id is "I" or "Imaj7" or "Iadd9" or "vi7" or "vi" or "IVmaj7" or "IV" or "ii7" or "iii7").ToList();
            if (openers.Count == 0) openers = pool;

            var slots = new BarHarmonicSlot[8];
            var transitions = new List<string>();
            void LogMove(ChordStep from, ChordStep to) => transitions.Add($"{hCtx}:move:{from.Id}:{to.Id}");

            ChordStep bar0 = PickBanditArm($"{hCtx}:start", openers, c => c.Id, rng, c =>
                wildcard ? 1.0f
                : hProf.MinorCenter
                    ? (c.SemitoneOffset == 9 ? 1.75f : c.SemitoneOffset == 0 ? 0.85f : 1.0f)
                    : (c.SemitoneOffset == 0 ? 1.35f : 1.0f));
            slots[0] = new BarHarmonicSlot(bar0);
            usedChords.Add(bar0.Id);
            transitions.Add($"{hCtx}:start:{bar0.Id}");

            ChordStep prevEffective = bar0;
            int holdStreak = 0;

            for (int b = 1; b < 8; b++)
            {
                usedChords.Add(slots[b - 1].Main.Id);
                if (slots[b - 1].Pickup is { } pk) usedChords.Add(pk.Id);
                bool isCadenceBar = (b == 3 || b == 7);
                bool isPhraseBStart = (b == 4);

                bool canHold = !wildcard && !isChordDrill && !isPhraseBStart
                            && holdStreak < hProf.MaxConsecutiveHolds
                            && rng.NextDouble() < hProf.HoldChordChance;
                if (canHold)
                {
                    slots[b] = new BarHarmonicSlot(prevEffective);
                    holdStreak++;
                    continue;
                }
                holdStreak = 0;

                if (isPhraseBStart)
                {
                    bool cameFromPull = prevEffective.Role == "Dom" || prevEffective.Id is "iv" or "iv7";
                    bool takeLiberty = !cameFromPull || rng.NextDouble() < 0.28;

                    ChordStep chosen = takeLiberty
                        ? PickNext(prevEffective, c => c.Role == "Tonic" ? 1.25f : 1.0f)
                        : PickBanditArm($"{hCtx}:move:{prevEffective.Id}", tonics, c => c.Id, rng);

                    LogMove(prevEffective, chosen);
                    slots[b] = new BarHarmonicSlot(chosen);
                    prevEffective = chosen;
                    continue;
                }

                if (isCadenceBar)
                {
                    double cadProb = wildcard ? 0.72 : hProf.CadenceChance;
                    double splitProb = wildcard ? 0.48 : hProf.SplitBarChance;
                    bool wantCadence = dominantPulls.Count > 0 && rng.NextDouble() < cadProb;
                    if (wantCadence)
                    {
                        var pullPool = (trueFifths.Count > 0 && rng.NextDouble() < 0.75) ? trueFifths : dominantPulls;
                        bool splitBar = allowSplitBars && rng.NextDouble() < splitProb;
                        if (splitBar)
                        {
                            ChordStep pre = PickNext(prevEffective, c =>
                                c.Role == "Predom" ? 1.6f : c.Role == "SecDom" ? 1.3f : c.Role == "Dom" ? 0.35f : 0.9f);
                            ChordStep pickup = PickBanditArm($"{hCtx}:move:{pre.Id}", pullPool, c => c.Id, rng,
                                c => c.Id == pre.Id ? 0.1f : 1.0f);

                            double pickupBeat = rng.NextDouble() < 0.60 ? 2.0 : 3.0;

                            LogMove(prevEffective, pre);
                            LogMove(pre, pickup);
                            slots[b] = new BarHarmonicSlot(pre, pickup, pickupBeat);
                            prevEffective = pickup;
                            continue;
                        }
                        else
                        {
                            ChordStep dom = PickBanditArm($"{hCtx}:move:{prevEffective.Id}", pullPool, c => c.Id, rng,
                                c => c.Id == prevEffective.Id ? 0.15f : 1.0f);
                            LogMove(prevEffective, dom);
                            slots[b] = new BarHarmonicSlot(dom);
                            prevEffective = dom;
                            continue;
                        }
                    }

                    ChordStep freeEnd = PickNext(prevEffective);
                    LogMove(prevEffective, freeEnd);
                    slots[b] = new BarHarmonicSlot(freeEnd);
                    prevEffective = freeEnd;
                    continue;
                }

                if (b is 5 or 6 && rng.NextDouble() < (chordFocus ? 0.15 : 0.40) && slots[b - 4].Main.Id != prevEffective.Id)
                {
                    ChordStep echo = slots[b - 4].Main;
                    LogMove(prevEffective, echo);
                    slots[b] = new BarHarmonicSlot(echo);
                    prevEffective = echo;
                }
                else
                {
                    bool preCadence = (b == 2 || b == 6);
                    ChordStep next = PickNext(prevEffective, preCadence
                        ? c => c.Role is "Predom" or "SecDom" ? 1.35f : 1.0f
                        : null);
                    LogMove(prevEffective, next);
                    slots[b] = new BarHarmonicSlot(next);
                    prevEffective = next;
                }
            }

            LogMove(prevEffective, bar0);

            ApplyChordAnticipations(slots, groove, allowSplitBars, rng);
            ApplyPassingChords(slots, groove, allowSplitBars, rng);

            string FormatSlot(BarHarmonicSlot s) =>
                s.Pickup != null && !s.IsAnticipation && !s.IsPassingFill
                    ? $"{s.Main.Tag}/{s.Pickup.Tag}"
                    : s.Main.Tag;
            string name = string.Join(" - ", slots.Take(4).Select(FormatSlot));
            if (slots[7].Main.Id != slots[3].Main.Id || slots[7].Pickup?.Id != slots[3].Pickup?.Id)
                name += $" ({FormatSlot(slots[7])})";

            bool hasAdv = slots.Any(s => s.Main.Adventurous || (s.Pickup?.Adventurous ?? false));
            var prog = new ProgressionDef($"markov_{flavorId}", name, hasAdv, slots);
            return (prog, flavorId, hGroup, $"{hCtx}:flavor:{flavorId}", transitions);
        }

        // =====================================================================
        //  Double-time harmony: two chords per bar on beats 1 and 3
        // =====================================================================
        /// <summary>Idiomatic two-bar, four-chord loops for genres whose harmony moves every half bar.</summary>
        static readonly Dictionary<string, string[][]> DoubleTimeTemplates = new(StringComparer.Ordinal)
        {
            ["afrobeats"]    = new[] { new[] { "I", "IV", "V", "IV" }, new[] { "I", "IV", "vi", "V" }, new[] { "vi", "IV", "I", "V" }, new[] { "IV", "V", "iii7", "vi7" } },
            ["afro_swing"]   = new[] { new[] { "I", "IV", "V", "IV" }, new[] { "vi7", "IV", "I", "V" } },
            ["amapiano"]     = new[] { new[] { "Imaj7", "vi7", "ii7", "V7" }, new[] { "ii7", "V7", "Imaj7", "IVmaj7" } },
            ["dembow"]       = new[] { new[] { "vi", "IV", "I", "V" }, new[] { "I", "V", "vi", "IV" } },
            ["funk_pocket"]  = new[] { new[] { "vi7", "II7", "vi7", "II7" }, new[] { "ii7", "V7", "ii7", "V7" } },
            ["bossa_nova"]   = new[] { new[] { "ii7", "V7", "Imaj7", "VI7" }, new[] { "Imaj7", "VI7", "ii7", "V7" } },
            ["pop_backbeat"] = new[] { new[] { "I", "V", "vi", "IV" }, new[] { "vi", "IV", "I", "V" } },
            ["bedroom_pop"]  = new[] { new[] { "IVmaj7", "I", "vi7", "V" }, new[] { "I", "iii7", "IV", "V" } },
            ["neo_soul"]     = new[] { new[] { "IVmaj7", "iii7", "ii7", "Imaj7" }, new[] { "ii9", "V7", "Imaj7", "vi7" } },
            ["edm_4otfloor"] = new[] { new[] { "vi", "IV", "I", "V" }, new[] { "I", "V", "vi", "IV" } },
            ["prog_house"]   = new[] { new[] { "vi", "IV", "I", "V" }, new[] { "IV", "V", "vi", "I" } },
            ["chill_ukg"]    = new[] { new[] { "ii7", "V7", "Imaj7", "vi7" }, new[] { "vi7", "ii7", "IVmaj7", "V7" } },
            ["ukg_2step"]    = new[] { new[] { "ii7", "V7", "Imaj7", "vi7" }, new[] { "vi7", "ii7", "IVmaj7", "V7" } },
        };

        static double DoubleTimeChance(string gStyle) => gStyle switch
        {
            "afrobeats"                                          => 0.45,
            "funk_pocket" or "bossa_nova"                        => 0.35,
            "afro_swing" or "dembow"                             => 0.30,
            "pop_backbeat" or "amapiano"                         => 0.22,
            "bedroom_pop" or "chill_ukg" or "ukg_2step"          => 0.18,
            "neo_soul" or "edm_4otfloor" or "prog_house"         => 0.15,
            "boom_bap" or "chill_lofi" or "bass_house"           => 0.10,
            // Half-time, ambient and hardstyle feels rely on slow harmony
            "riddim_liquid" or "liquid_half" or "adv_halftime" or "deep_dubstep" or "dnb_liquid"
                or "ambient_cinematic" or "hardstyle" or "hard_4floor" => 0.0,
            _                                                    => 0.05,  // rare wildcard elsewhere
        };

        /// <summary>
        /// Sometimes turns the progression into double time: chords change on beats 1 and 3. Either an idiomatic
        /// genre loop (e.g. afrobeats I-IV | V-IV) or the generated 8-bar progression compressed into 4 bars and
        /// repeated. Chord drills and two-hand drills keep one chord per bar because the player holds a whole-bar chord.
        /// </summary>
        static ProgressionDef MaybeDoubleTime(ProgressionDef prog, PracticeSkill skill, GrooveDef groove, int bpm, Random rng, bool? force)
        {
            if (skill.Pattern is PracticePattern.TriadZones or PracticePattern.TriadInversions
                              or PracticePattern.SeventhChordZones or PracticePattern.TwoHandSplit) return prog;
            if (force == false) return prog;
            string gs = GrooveStyleId(groove);
            double chance = DoubleTimeChance(gs) * (bpm > 132 ? 0.3 : 1.0);
            if (force != true && rng.NextDouble() >= chance) return prog;

            bool allowAdv = skill.Pattern is not (PracticePattern.Landmarks or PracticePattern.Accidentals);
            var templates = DoubleTimeTemplates.TryGetValue(gs, out var tps)
                ? tps.Where(tp => tp.All(id => ChordLib.TryGetValue(id, out var c) && (allowAdv || !c.Adventurous))).ToArray()
                : Array.Empty<string[]>();

            var seq = new ChordStep[16];
            if (templates.Length > 0 && rng.NextDouble() < 0.6)
            {
                var tp = templates[rng.Next(templates.Length)];
                for (int i = 0; i < 16; i++) seq[i] = ChordLib[tp[i % 4]];
                // A little freedom: sometimes the last half-bar turns around through the dominant
                if (rng.NextDouble() < 0.30 && seq[15].SemitoneOffset != 7)
                    seq[15] = ChordLib[allowAdv && rng.NextDouble() < 0.5 ? "Vsus4" : "V"];
            }
            else
            {
                // Compress the generated 8 bars into 4 (two chords per bar), then repeat
                var mains = prog.Slots.Select(sl => sl.Main).ToArray();
                for (int i = 0; i < 16; i++) seq[i] = mains[i % mains.Length];
            }

            var slots = new BarHarmonicSlot[8];
            for (int b = 0; b < 8; b++)
            {
                var a = seq[2 * b]; var c = seq[2 * b + 1];
                slots[b] = a.Id == c.Id ? new BarHarmonicSlot(a, IsDoubleTime: true)
                                        : new BarHarmonicSlot(a, c, 2.0, IsDoubleTime: true);
            }
            string Fmt(BarHarmonicSlot sl) => sl.Pickup != null ? $"{sl.Main.Tag} {sl.Pickup.Tag}" : sl.Main.Tag;
            string name = string.Join(" | ", slots.Take(seq.Take(8).SequenceEqual(seq.Skip(8).Take(8)) && seq.Take(4).SequenceEqual(seq.Skip(4).Take(4)) ? 2 : 4).Select(Fmt)) + " (double time)";
            bool adv = slots.Any(sl => sl.Main.Adventurous || (sl.Pickup?.Adventurous ?? false));
            return new ProgressionDef(prog.Id + "_dt", name, adv, slots);
        }

        // =====================================================================
        //  Song form: B sections, drum-less intros, breakdowns
        // =====================================================================
        /// <summary>
        /// Occasionally gives a drill a real song shape, matched to its genre and length:
        ///  - an A/B/A form where a contrasting progression takes over for an 8-bar block (16+ bars),
        ///  - a drum-less intro (2/4/8 bars depending on length) that ends with a fill bringing the kit in,
        ///  - a 2-bar breakdown at the start of the final 8 bars (kick-and-bass drop for club styles, full
        ///    drum stop for band styles) that re-enters with a fill.
        /// Most drills still get none of these; the player's part is never changed.
        /// </summary>
        static void PlanSongForm(DrillArrangement arr, PracticeSkill skill, int bars, int bpm, Random rng, string? forced)
        {
            arr.ProgressionB = null; arr.SectionPlan = null; arr.SectionBars = 8; arr.IntroBars = 0; arr.BreakStart = -1; arr.BreakLen = 0;
            var parts = new List<string>();
            if (bars < 8) { arr.FormName = "loop"; return; }
            string gs = GrooveStyleId(arr.Groove);
            bool club = IsElectronicPalette(arr.Palette) || gs is "edm_4otfloor" or "prog_house" or "bass_house" or "hard_4floor" or "hardstyle"
                        or "ukg_2step" or "chill_ukg" or "dnb_liquid" or "riddim_liquid" or "liquid_half" or "deep_dubstep" or "adv_break";
            bool ambient = gs == "ambient_cinematic";
            bool chordDrill = skill.Pattern is PracticePattern.TriadZones or PracticePattern.TriadInversions
                                             or PracticePattern.SeventhChordZones or PracticePattern.TwoHandSplit;
            var force = (forced ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
            bool none = force.Contains("none");
            bool F(string k) => force.Contains(k);

            // 1. Contrasting B section
            // Chord drills change progression much more often, and from 8 bars up (4-bar sections when short)
            double pB = chordDrill ? (bars >= 24 ? 0.85 : bars >= 16 ? 0.75 : 0.55)
                                   : bars >= 24 ? 0.45 : bars >= 16 ? 0.25 : 0.0;
            if (ambient) pB *= 0.7;
            int minBBars = chordDrill ? 8 : 16;
            if (!none && bars >= minBBars && (F("ab") || (force.Length == 0 && rng.NextDouble() < pB)))
            {
                ProgressionDef? b = null;
                for (int tries = 0; tries < 6 && b == null; tries++)
                {
                    var (cand, _, _, _, _) = GenerateMarkovProgression(skill, arr.Groove, rng);
                    if (cand.Name == arr.Progression.Name || cand.Slots[0].Main.Id == arr.Progression.Slots[0].Main.Id) continue;
                    b = cand;
                }
                if (b != null)
                {
                    // Contrast in harmonic rhythm too: a double-time A usually gets a one-chord-per-bar B, and vice versa
                    bool aDouble = arr.Progression.Slots.Any(sl => sl.IsDoubleTime);
                    b = MaybeDoubleTime(b, skill, arr.Groove, bpm, rng, aDouble ? (rng.NextDouble() < 0.7 ? false : null) : null);
                    arr.ProgressionB = b;
                    // Short chord drills switch every 4 bars; otherwise sections are 8-bar blocks
                    arr.SectionBars = chordDrill && bars < 16 ? 4 : 8;
                    int blocks = (bars + arr.SectionBars - 1) / arr.SectionBars;
                    arr.SectionPlan = blocks switch
                    {
                        2 => new[] { 0, 1 },
                        3 => new[] { 0, 1, 0 },
                        6 => rng.NextDouble() < 0.5 ? new[] { 0, 0, 1, 0, 1, 0 } : new[] { 0, 1, 0, 0, 1, 0 },
                        _ => Enumerable.Range(0, blocks).Select(i => i % 2).ToArray(),
                    };
                    parts.Add("A/B: " + string.Join("", arr.SectionPlan.Select(x => x == 0 ? 'A' : 'B')) + " | B = " + b.Name);
                }
            }

            // 2. Drum-less intro (chord drills keep drums from bar 1 so the pulse is there for the chords)
            double pIntro = ambient ? 0.45 : club ? 0.35
                          : gs is "neo_soul" or "bedroom_pop" or "chill_lofi" or "boom_bap" or "bossa_nova" or "pop_backbeat" ? 0.30 : 0.20;
            if (bars == 8) pIntro *= 0.5;
            if (chordDrill) pIntro *= 0.4;
            if (!none && (F("intro") || (force.Length == 0 && rng.NextDouble() < pIntro)))
            {
                arr.IntroBars = bars switch { <= 8 => 2, 16 => 4, 24 => rng.NextDouble() < 0.5 ? 4 : 8, _ => 8 };
                parts.Add($"intro {arr.IntroBars} bars");
            }

            // 3. Breakdown at the top of the last 8 bars
            double pBreak = bars < 16 ? 0.0 : club ? 0.40 : ambient ? 0.15 : 0.30;
            if (!none && bars >= 16 && (F("break") || (force.Length == 0 && rng.NextDouble() < pBreak)))
            {
                arr.BreakStart = bars - 8;
                arr.BreakLen = 2;
                arr.BreakKickOnly = club ? rng.NextDouble() < 0.7 : rng.NextDouble() < 0.3;
                if (arr.BreakStart < arr.IntroBars + 2) arr.BreakStart = -1;   // never straight after the intro
                else parts.Add($"breakdown bars {arr.BreakStart + 1}-{arr.BreakStart + 2} ({(arr.BreakKickOnly ? "kick out" : "drums out")})");
            }
            arr.FormName = parts.Count == 0 ? "straight" : string.Join("; ", parts);
        }

        static DrillArrangement CreateDrillArrangement(PracticeSkill skill, int bpm, int keySig, int bars = 0)
        {
#if DEV_TOOLS
            // DEV: --palette <id> forces the instrument palette (auditioning / testing instruments)
            int forceIdx = Array.IndexOf(Environment.GetCommandLineArgs(), "--palette");
            string? forcedPalette = forceIdx >= 0 && forceIdx + 1 < Environment.GetCommandLineArgs().Length
                ? Environment.GetCommandLineArgs()[forceIdx + 1] : null;
#endif
            EnsureHarvestedPatternsLoaded();
            int band = TempoBandFor(bpm);
            string ctx = $"b{band}";

            var groovePool = (band switch
            {
                0 => Grooves.Where(g => g.Id is "chill_lofi" or "pop_backbeat"
                    or "neo_soul" or "boom_bap" or "bedroom_pop" or "ambient_cinematic" or "bossa_nova" ),
                1 => Grooves.Where(g => g.Id is "pop_backbeat" or "dembow" or "afro_swing" or "amapiano" or "adv_synco"
                    or "boom_bap" or "neo_soul" or "bossa_nova" or "bedroom_pop" or "afrobeats" or "funk_pocket"),
                2 => Grooves.Where(g => g.Id is "edm_4otfloor" or "ukg_2step" or "dembow" or "afro_swing" or "amapiano" or "adv_synco" or "adv_break" or "pop_backbeat" or "bass_house" or "prog_house"
                    or "afrobeats" or "funk_pocket" or "bedroom_pop"
                    // half-time sits comfortably at 105-129 too (a 60-65 BPM feel, like deep 120-130 dubstep)
                    or "adv_halftime" or "liquid_half" or "deep_dubstep" or "riddim_liquid"
                    or "dubstep_2bar" or "trap_half" or "future_bass" or "halftime_2bar"),
                _ => Grooves.Where(g => g.Id is "edm_4otfloor" or "hard_4floor" or "riddim_liquid" or "adv_halftime" or "dnb_liquid" or "ukg_2step" or "adv_break" or 
                    "liquid_half" or "bass_house" or "prog_house" or "hardstyle" or "deep_dubstep" or "chill_ukg"
                    or "dubstep_2bar" or "trap_half" or "future_bass" or "halftime_2bar"),
            }).ToList();
            // Harvested grooves join the pool at their own tempo band, or wherever their genre's built-in groove is
            // used (a 144 BPM riddim reference still shapes an 80 BPM half-time riddim drill)
            var bandStyles = new HashSet<string>(groovePool.Select(g => g.Id));
            var groovePoolArr = groovePool.Concat(harvestedGrooves.Where(g =>
                g.TempoBandOverride == band || bandStyles.Contains(GrooveStyleId(g)))).ToArray();

            // Even mix of feels: choose the family uniformly, then let the learned ratings pick the genre within it
            var families = groovePoolArr.Select(GrooveFamily).Distinct().ToArray();
            string family = families[practiceRng.Next(families.Length)];
            var familyPool = groovePoolArr.Where(g => GrooveFamily(g) == family).ToArray();
            var chosenGroove = PickBanditArm($"{ctx}:groove", familyPool, g => g.Id, practiceRng);
#if DEV_TOOLS
            // DEV: --groove <id> forces the drum groove / genre (auditioning new styles at any tempo)
            int forceGrooveIdx = Array.IndexOf(Environment.GetCommandLineArgs(), "--groove");
            if (forceGrooveIdx >= 0 && forceGrooveIdx + 1 < Environment.GetCommandLineArgs().Length)
            {
                string gid = Environment.GetCommandLineArgs()[forceGrooveIdx + 1];
                var fg = Grooves.FirstOrDefault(x => x.Id == gid);
                if (fg != null) chosenGroove = fg;
                else Console.WriteLine($"[groove] unknown id '{gid}', using {chosenGroove.Id}");
            }
#endif
            var (prog, flavorId, harmonyGroup, chordArmKey, transKeys) = GenerateMarkovProgression(skill, chosenGroove, practiceRng);
            bool? forceDouble = null;
#if DEV_TOOLS
            // DEV: --doubletime on|off forces or forbids two-chords-per-bar harmony
            int dtIdx = Array.IndexOf(Environment.GetCommandLineArgs(), "--doubletime");
            if (dtIdx >= 0 && dtIdx + 1 < Environment.GetCommandLineArgs().Length)
                forceDouble = Environment.GetCommandLineArgs()[dtIdx + 1] != "off";
#endif
            prog = MaybeDoubleTime(prog, skill, chosenGroove, bpm, practiceRng, forceDouble);

            var paletteList = (band switch
            {
                0 => Palettes.Where(p => p.Id is "fm_rhodes" or "felt_piano" or "lofi_tape" or "chill_pad" or "shimmer_auv" or "liquid_riddim" or "liquid_wub" or "deep_wobble" or "future_bass" or "dubrath_reese" or "dubrath_wub"
                    or "glass_keys" or "string_ensemble" or "kalimba_dream" or "music_box" or "choir_gospel"
                    or "flugel_dusk" or "tape_analog"),
                1 => Palettes.Where(p => p.Id is "fm_rhodes" or "amapiano_log" or "nylon_groove" or "guitar_arp" or "gospel_organ" or "fm_marimba" or "funk_keys" or "synth_brass" or "vital_morph" or "future_bass" or "liquid_riddim" or "liquid_wub" or "deep_wobble" or "pulse_wub" or "shimmer_auv" or "future_vox"
                    or "glass_keys" or "string_ensemble" or "choir_gospel" or "steel_pan" or "kalimba_dream" or "music_box" or "pizz_pop" or "island_skank" or "finger_funk"
                    or "wurli_soul" or "flugel_dusk" or "tape_analog"),
                2 => Palettes.Where(p => p.Id is "edm_saw" or "amapiano_log" or "fm_rhodes" or "gospel_organ" or "synth_brass" or "shimmer_auv" or "acid_drive" or "vital_morph" or "fm_marimba" or "funk_keys" or "dubrath_reese" or "future_bass" or "big_room" or "liquid_wub" or "deep_wobble" or "pulse_wub" or "bass_house" or "bh_grit_sustain" or "bh_wonk" or "bh_aggro_reese" or "bh_donk" or "prog_house" or "future_vox"
                    or "steel_pan" or "pizz_pop" or "island_skank" or "finger_funk" or "choir_gospel" or "glass_keys" or "string_ensemble"
                    or "wurli_soul" or "tape_analog"),
                _ => Palettes.Where(p => p.Id is "edm_saw" or "acid_drive" or "dubrath_reese" or "vital_morph" or "adv_chip" or "synth_brass" or "shimmer_auv" or "big_room" or "future_bass" or "liquid_riddim" or "liquid_wub" or "deep_wobble" or "pulse_wub" or "dubrath_wub" or "bass_house" or "bh_grit_sustain" or "bh_wonk" or "bh_aggro_reese" or "bh_donk" or "prog_house" or "future_vox"
                    or "pizz_pop" or "finger_funk" or "island_skank" or "choir_gospel"),
            }).ToList();

            EnsureCustomSoundBanksLoaded();
            if (multiSampleBanks.Count > 0)
            {
                paletteList.Add(new PaletteDef(
                    "custom_vital", "Custom Vital Patch", false,
                    band >= 2 ? "PluckSaw" : "WarmSub", "MultiSample",
                    band >= 2 ? 0.55f : 0.16f,
                    band >= 2 ? "HouseStabs" : "StrumHold",
                    0.20f, 0.28f, 0.12f));
            }
            // Genre coherence: the newer genres draw from their own curated palette list (whatever the tempo band),
            // and acoustic grooves never get harsh club basses. Falls back to the band pool if nothing fits.
            string gStyleForPal = GrooveStyleId(chosenGroove);
            if (GenrePalettes.TryGetValue(gStyleForPal, out var genreIds))
            {
                var curated = Palettes.Where(p => Array.IndexOf(genreIds, p.Id) >= 0).ToList();
                if (curated.Count > 0) paletteList = curated;
            }
            else
            {
                var fitting = paletteList.Where(p => PaletteFitsGroove(p, gStyleForPal)).ToList();
                if (fitting.Count > 0) paletteList = fitting;
            }
            var palettePool = paletteList.ToArray();

            bool muteChords = skill.Pattern is PracticePattern.Accidentals
                            or PracticePattern.TriadZones
                            or PracticePattern.TriadInversions
                            or PracticePattern.SeventhChordZones
                            or PracticePattern.TwoHandSplit;

            string gStyle = GrooveStyleId(chosenGroove);
            var chosenPalette = PickBanditArm($"{ctx}:pal", palettePool, p => p.Id, practiceRng, p =>
            {
                if (gStyle is "riddim_liquid" or "liquid_half" &&
                    p.Id is "dubrath_wub" or "liquid_wub" or "deep_wobble" or "pulse_wub" or "liquid_riddim" or "dubrath_reese" or "shimmer_auv" or "future_bass")
                    return 1.45f;
                if (gStyle == "dnb_liquid" &&
                    p.Id is "dubrath_wub" or "liquid_riddim" or "liquid_wub" or "shimmer_auv" or "dubrath_reese" or "fm_rhodes")
                    return 1.40f;
                if (gStyle == "bass_house")
                    return p.Id is "bass_house" or "bh_grit_sustain" or "bh_wonk" or "bh_aggro_reese" or "bh_donk" ? 2.2f
                         : p.Id is "acid_drive" or "dubrath_wub" or "dubrath_reese" or "deep_wobble" ? 1.3f : 0.75f;
                if (gStyle == "prog_house")
                    return p.Id is "prog_house" ? 2.2f : p.Id is "edm_saw" or "big_room" or "shimmer_auv" or "future_vox" ? 1.3f : 0.8f;
                if (gStyle == "ukg_2step" &&
                    p.Id is "deep_wobble" or "pulse_wub" or "fm_rhodes" or "funk_keys" or "vital_morph" or "acid_drive" or "wurli_soul")
                    return 1.35f;
                if (gStyle == "amapiano")
                    return p.Id == "amapiano_log" ? 2.4f : p.Id is "steel_pan" or "kalimba_dream" ? 1.6f : p.Id is "fm_rhodes" or "gospel_organ" or "lofi_tape" or "felt_piano" or "wurli_soul" ? 1.35f : 0.75f;
                if (gStyle is "chill_lofi" or "adv_halftime" or "liquid_half")
                    return p.Id is "kalimba_dream" or "music_box" or "glass_keys" or "felt_piano" or "lofi_tape" or "chill_pad" or "flugel_dusk" or "tape_analog" ? 1.5f : 1.0f;
                if (gStyle == "pop_backbeat")
                    return p.Id is "pizz_pop" or "string_ensemble" or "glass_keys" or "finger_funk" or "felt_piano" or "wurli_soul" ? 1.5f : 1.0f;
                if (gStyle is "afro_swing" or "dembow")
                    return p.Id is "steel_pan" or "island_skank" or "kalimba_dream" ? 1.6f : 1.0f;
                // Signature rig of each new genre gets a strong (but not exclusive) preference
                if (GenrePalettes.TryGetValue(gStyle, out var sig) && sig.Length > 0)
                    return p.Id == sig[0] ? 2.0f : Array.IndexOf(sig, p.Id) is 1 or 2 ? 1.3f : 1.0f;
                return 1.0f;
            });
#if DEV_TOOLS
            if (forcedPalette != null)
            {
                var forced = Palettes.FirstOrDefault(p => p.Id == forcedPalette);
                if (forced != null) chosenPalette = forced;
                else Console.WriteLine($"[palette] unknown id '{forcedPalette}', using {chosenPalette.Id}");
            }
#endif

            var arrangement = new DrillArrangement
            {
                KeySig = keySig,
                Bpm = bpm,
                TempoBand = band,
                HarmonyGroup = harmonyGroup,
                FlavorId = flavorId,
                ChordArmKey = chordArmKey,
                Progression = prog,
                Groove = chosenGroove,
                Palette = chosenPalette,
                TransitionKeys = transKeys,
                MuteBackingChords = muteChords,
                Seed = practiceRng.Next()
            };
            if (bars > 0)
            {
                string? forcedForm = null;
#if DEV_TOOLS
                // DEV: --form none | ab,intro,break (comma-separated) forces the song-form devices
                int fIdx = Array.IndexOf(Environment.GetCommandLineArgs(), "--form");
                if (fIdx >= 0 && fIdx + 1 < Environment.GetCommandLineArgs().Length) forcedForm = Environment.GetCommandLineArgs()[fIdx + 1];
#endif
                PlanSongForm(arrangement, skill, bars, bpm, new Random(arrangement.Seed ^ 0x5F0A), forcedForm);
            }
            return arrangement;
        }

        // =====================================================================
        //  Closest-Octave Voice Leading Helper
        // =====================================================================
        /// <summary>
        /// Genre colour for the backing voicing only (the melody keeps the plain functional chord): jazzy styles
        /// get 7ths and 9ths, pop/indie/ambient get add9 / sus2 shimmer, hard electronic styles stay as clean triads.
        /// Extensions are chosen deterministically per chord so a repeated chord always keeps the same colour.
        /// </summary>
        static ChordStep ColorChord(ChordStep ch, string gStyle, int seed)
        {
            var set = new HashSet<int>(ch.Intervals.Select(iv => ((iv % 12) + 12) % 12));
            bool maj3 = set.Contains(4), min3 = set.Contains(3), p5 = set.Contains(7);
            bool b7 = set.Contains(10), M7 = set.Contains(11), dim = set.Contains(6) && min3;
            bool triad = set.Count == 3 && p5 && (maj3 || min3);
            uint h = (uint)seed * 31u;
            foreach (char c in ch.Id) h = h * 131u + c;     // stable across runs (string.GetHashCode is randomised)
            h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
            double roll = (h % 1000) / 1000.0;

            var outIv = new List<int>(ch.Intervals);
            void Add(int iv) { if (!outIv.Any(x => ((x % 12) + 12) % 12 == iv % 12)) outIv.Add(iv); }

            switch (gStyle)
            {
                case "neo_soul" or "bossa_nova" or "chill_lofi" or "chill_ukg" or "ukg_2step" or "amapiano":
                    if (dim) break;
                    if (triad && min3) { Add(10); Add(14); }              // m -> m9
                    else if (triad && maj3) { Add(14); if (gStyle is "bossa_nova" or "neo_soul" && roll < 0.5) Add(9); } // add9 / 6-9
                    else if (M7 || b7) Add(14);                          // maj9, m9, dom9
                    break;
                case "boom_bap" or "funk_pocket":
                    if (dim) break;
                    if (triad && min3) Add(10);                         // m7: the classic dusty / funky minor
                    else if (b7 && maj3) Add(14);                       // dominant 9 (funk)
                    else if (triad && maj3 && roll < 0.5) Add(14);
                    break;
                case "bedroom_pop" or "ambient_cinematic" or "afrobeats" or "pop_backbeat" or "prog_house":
                    if (triad && maj3)
                    {
                        if (gStyle is "ambient_cinematic" or "bedroom_pop" && ch.SemitoneOffset is 0 or 5 && roll < 0.35)
                        { outIv.RemoveAll(x => ((x % 12) + 12) % 12 == 4); Add(2); } // sus2 shimmer on I / IV
                        else if (roll < 0.6) Add(14);
                    }
                    else if (triad && min3 && gStyle is "ambient_cinematic" && roll < 0.5) Add(10);
                    break;
                case "hardstyle" or "hard_4floor" or "deep_dubstep":
                    if (!dim && (maj3 || min3) && p5)
                        outIv = outIv.Where(x => (((x % 12) + 12) % 12) is 0 or 3 or 4 or 7).ToList(); // big clean triads
                    break;
            }
            return outIv.Count == ch.Intervals.Length && outIv.SequenceEqual(ch.Intervals) ? ch : ch with { Intervals = outIv.ToArray() };
        }

        /// <summary>
        /// Picks the inversion / octave placement of every chord tone that moves least from the previous voicing
        /// (sorted-matching distance), keeps the top voice smooth, avoids muddy close intervals low down and
        /// semitone clusters, and stays inside the A2..F4 window. Five-note chords drop the 5th (then the root,
        /// which the bass already plays) so extended chords stay clear.
        /// </summary>
        static List<int> VoiceLeadChord(int tonic, ChordStep ch, List<int>? prevVoicing)
        {
            const int Lo = 45, Hi = 65;          // A2..F4 window
            const float Center = 55f;
            var ivs = ch.Intervals.Select(iv => ((iv % 12) + 12) % 12).Distinct().ToList();
            if (ivs.Count >= 5 && ivs.Contains(7) && ivs.Contains(0)) ivs.Remove(7);
            if (ivs.Count >= 5) ivs.Remove(0);
            var pcs = ivs.Select(iv => (tonic + ch.SemitoneOffset + iv) % 12 + 12).Select(x => x % 12).Distinct().ToList();

            var cands = new int[pcs.Count][];
            for (int i = 0; i < pcs.Count; i++)
            {
                var list = new List<int>(3);
                for (int m = Lo; m <= Hi; m++) if (m % 12 == pcs[i]) list.Add(m);
                cands[i] = list.ToArray();
            }

            int[]? prevSorted = prevVoicing is { Count: > 0 } ? prevVoicing.OrderBy(x => x).ToArray() : null;
            int[] cur = new int[pcs.Count];
            int[] best = Array.Empty<int>();
            float bestCost = float.MaxValue;

            float MatchCost(int[] a, int[] b)
            {
                if (a.Length == b.Length)
                {
                    float c = 0f;
                    for (int i = 0; i < a.Length; i++) c += Math.Abs(a[i] - b[i]);
                    return c;
                }
                float ca = 0f, cb = 0f;
                foreach (int x in a) { int d = int.MaxValue; foreach (int y in b) d = Math.Min(d, Math.Abs(x - y)); ca += d; }
                foreach (int y in b) { int d = int.MaxValue; foreach (int x in a) d = Math.Min(d, Math.Abs(x - y)); cb += d; }
                return ca + 0.5f * cb;
            }

            void Search(int i)
            {
                if (i == pcs.Count)
                {
                    var v = (int[])cur.Clone();
                    Array.Sort(v);
                    float cost = 0f;
                    int span = v[^1] - v[0];
                    if (span > 14) cost += (span - 14) * 0.8f;
                    for (int k = 1; k < v.Length; k++)
                    {
                        int gap = v[k] - v[k - 1];
                        if (gap == 0) return;
                        if (v[k - 1] < 52 && gap < 3) cost += 6f;      // low-interval limit: no mud under E3
                        else if (gap == 1) cost += 2.5f;              // avoid semitone clusters
                    }
                    float mean = (float)v.Average();
                    if (prevSorted != null)
                        cost += MatchCost(v, prevSorted) + 0.6f * Math.Abs(v[^1] - prevSorted[^1]) + 0.25f * Math.Abs(mean - Center);
                    else
                        cost += Math.Abs(mean - Center) + span * 0.1f;
                    if (cost < bestCost) { bestCost = cost; best = v; }
                    return;
                }
                foreach (int m in cands[i]) { cur[i] = m; Search(i + 1); }
            }

            if (pcs.Count > 0 && cands.All(c => c.Length > 0)) Search(0);
            if (best.Length == 0)
                return pcs.Select(pc => 48 + pc).Distinct().OrderBy(x => x).ToList();
            return best.ToList();
        }

        // =====================================================================
        //  Safe .WAV Drum Sample Bank + Procedural Fallback Drums
        // =====================================================================
        record DrumSample(string Name, string Folder, float[] Audio);

        static readonly Dictionary<string, List<DrumSample>> drumSamples = new(StringComparer.OrdinalIgnoreCase);
        static bool drumSamplesLoaded;

        // Per-sample trim in dB (negative = quieter, positive = louder).
        // Works with or without the ".wav" extension (case-insensitive).
        static readonly Dictionary<string, float> SampleGainDb = new(StringComparer.OrdinalIgnoreCase)
        {
            ["dubstep-snare_G"] = -7.5f,
            ["dry-reggaeton-snare"] = -7.5f,
        };

        static void EnsureDrumSamplesLoaded()
        {
            if (drumSamplesLoaded) return;
            drumSamplesLoaded = true;

            string root = Path.Combine("Assets", "PracticeSamples");
            string[] slots = { "Kick", "Snare", "HatClosed", "HatOpen", "Rim", "Clap", "Ride", "Crash", "Shaker", "CongaHi", "CongaLo", "Tom" };

            foreach (string slot in slots)
            {
                var list = new List<DrumSample>();
                string dir = Path.Combine(root, slot);
                if (Directory.Exists(dir))
                {
                    foreach (string file in Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories))
                    {
                        var mono = LoadWavAsMono44k(file);
                        if (mono == null || mono.Length == 0) continue;

                        string relDir = Path.GetRelativePath(dir, Path.GetDirectoryName(file) ?? dir);
                        string folder = relDir == "." ? "" : relDir.Replace('\\', '/');
                        string fileName = Path.GetFileName(file);
                        string name = Path.GetFileNameWithoutExtension(file);

                        if (SampleGainDb.TryGetValue(name, out float db) || SampleGainDb.TryGetValue(fileName, out db))
                        {
                            float gain = MathF.Pow(10f, db / 20f);
                            for (int i = 0; i < mono.Length; i++) mono[i] *= gain;
                        }

                        list.Add(new DrumSample(name, folder, mono));
                    }
                }
                drumSamples[slot] = list;
            }
        }

        static readonly Dictionary<string, float[]> fallbackDrumCache = new(StringComparer.OrdinalIgnoreCase);

        static float[] GetDrumSample(string slot, Random rng)
        {
            EnsureDrumSamplesLoaded();
            if (drumSamples.TryGetValue(slot, out var list) && list.Count > 0)
                return list[rng.Next(list.Count)].Audio;

            if (fallbackDrumCache.TryGetValue(slot, out var cached))
                return cached;

            var fixedRng = new Random(slot.GetHashCode());
            float[] synth = slot switch
            {
                "Kick"    => SynthKick(),
                "Snare"   => SynthSnare(fixedRng),
                "HatOpen" => SynthHat(0.16f, fixedRng),
                "Rim"     => SynthRim(),
                "Clap"    => SynthClap(fixedRng),
                "Crash"   => SynthCrash(fixedRng),
                _         => SynthHat(0.03f, fixedRng)
            };
            fallbackDrumCache[slot] = synth;
            return synth;
        }

        static float[]? TryGetDrumSample(string slot, Random rng)
        {
            EnsureDrumSamplesLoaded();
            if (drumSamples.TryGetValue(slot, out var list) && list.Count > 0)
                return list[rng.Next(list.Count)].Audio;
            return null;
        }

        // =====================================================================
        //  Vital Wavetable Bank & Multi-Sampled Instrument Bank
        // =====================================================================
        record WavetableBank(string Name, float[] Data, int FrameCount);
        record MultiSampleZone(int RootMidi, float[] Samples);
        record MultiSampleBank(string Name, List<MultiSampleZone> Zones);

        static readonly List<WavetableBank> wavetableBanks = new();
        static readonly List<MultiSampleBank> multiSampleBanks = new();
        static bool customBanksLoaded;

        static void EnsureCustomSoundBanksLoaded()
        {
            if (customBanksLoaded) return;
            customBanksLoaded = true;

            // 1. Load Vital-exported .wav wavetables (2048 samples per single-cycle frame)
            string wtDir = Path.Combine("Assets", "PracticeSamples", "Wavetables");
            if (Directory.Exists(wtDir))
            {
                foreach (string file in Directory.GetFiles(wtDir, "*.wav"))
                {
                    var raw = LoadWavAsMono44k(file, resampleTo44k: false);
                    if (raw != null && raw.Length >= 2048)
                    {
                        int frames = Math.Max(1, raw.Length / 2048);
                        wavetableBanks.Add(new WavetableBank(Path.GetFileNameWithoutExtension(file), raw, frames));
                    }
                }
            }

            // Built-in procedural morphing wavetables so VitalWT works even before exporting from Vital
            if (wavetableBanks.Count == 0)
            {
                wavetableBanks.Add(BuildProceduralWavetable("GlassMorph", frames: 32, formantStyle: false));
                wavetableBanks.Add(BuildProceduralWavetable("VocalSaw",   frames: 32, formantStyle: true));
            }

            // 2. Load multi-sampled instrument folders: Assets/PracticeSamples/Instruments/<PatchName>/*.wav
            string instRoot = Path.Combine("Assets", "PracticeSamples", "Instruments");
            if (Directory.Exists(instRoot))
            {
                foreach (string dir in Directory.GetDirectories(instRoot))
                {
                    var zones = new List<MultiSampleZone>();
                    foreach (string file in Directory.GetFiles(dir, "*.wav"))
                    {
                        int? rootMidi = ParseMidiFromFileName(Path.GetFileNameWithoutExtension(file));
                        if (!rootMidi.HasValue) continue;
                        var samples = LoadWavAsMono44k(file, resampleTo44k: true);
                        if (samples != null && samples.Length > 256)
                            zones.Add(new MultiSampleZone(rootMidi.Value, samples));
                    }
                    if (zones.Count > 0)
                    {
                        zones.Sort((a, b) => a.RootMidi.CompareTo(b.RootMidi));
                        multiSampleBanks.Add(new MultiSampleBank(Path.GetFileName(dir), zones));
                    }
                }
            }
        }

        static WavetableBank BuildProceduralWavetable(string name, int frames, bool formantStyle)
        {
            float[] data = new float[frames * 2048];
            for (int f = 0; f < frames; f++)
            {
                float morph = f / (float)Math.Max(1, frames - 1);
                float maxAbs = 0.001f;
                int offset = f * 2048;

                for (int i = 0; i < 2048; i++)
                {
                    float phase = MathF.Tau * (i / 2048f);
                    float sum = 0f;
                    int harmonics = 18;
                    for (int h = 1; h <= harmonics; h++)
                    {
                        float amp;
                        if (formantStyle)
                        {
                            // Sweeping vocal formant peak across harmonics 2..12
                            float peak = 2.0f + morph * 9.5f;
                            float d = h - peak;
                            amp = (1f / MathF.Pow(h, 0.7f)) * (0.22f + MathF.Exp(-(d * d) / 4.5f));
                        }
                        else
                        {
                            // Smooth sine -> glassy harmonic shimmer -> warm saw-bell
                            float tilt = 1.6f - morph * 0.95f;
                            float evenBoost = (h % 2 == 0) ? (0.3f + morph * 0.9f) : 1.0f;
                            amp = evenBoost / MathF.Pow(h, tilt);
                        }
                        sum += amp * MathF.Sin(h * phase);
                    }
                    data[offset + i] = sum;
                    maxAbs = Math.Max(maxAbs, MathF.Abs(sum));
                }

                float inv = 0.92f / maxAbs;
                for (int i = 0; i < 2048; i++) data[offset + i] *= inv;
            }
            return new WavetableBank(name, data, frames);
        }

        static float SampleWavetable(WavetableBank wt, float u, float morph01)
        {
            float fPos = Math.Clamp(morph01, 0f, 1f) * (wt.FrameCount - 1);
            int f0 = (int)fPos;
            int f1 = Math.Min(wt.FrameCount - 1, f0 + 1);
            float fFrac = fPos - f0;

            float sPos = (u - MathF.Floor(u)) * 2048f;
            int s0 = (int)sPos & 2047;
            int s1 = (s0 + 1) & 2047;
            float sFrac = sPos - (int)sPos;

            int o0 = f0 * 2048, o1 = f1 * 2048;
            float v0 = wt.Data[o0 + s0] * (1f - sFrac) + wt.Data[o0 + s1] * sFrac;
            float v1 = wt.Data[o1 + s0] * (1f - sFrac) + wt.Data[o1 + s1] * sFrac;
            return v0 * (1f - fFrac) + v1 * fFrac;
        }

        static int? ParseMidiFromFileName(string name)
        {
            if (int.TryParse(name.Trim(), out int direct) && direct is >= 21 and <= 108) return direct;
            var m = System.Text.RegularExpressions.Regex.Match(name, @"(?i)(?:^|[_\-\s])([A-G])(#|s|b)?(-?\d)$");
            if (!m.Success) return null;

            int basePc = char.ToUpperInvariant(m.Groups[1].Value[0]) switch
            {
                'C' => 0, 'D' => 2, 'E' => 4, 'F' => 5, 'G' => 7, 'A' => 9, 'B' => 11, _ => 0
            };
            string acc = m.Groups[2].Value.ToLowerInvariant();
            if (acc is "#" or "s") basePc++;
            else if (acc == "b") basePc--;

            int oct = int.Parse(m.Groups[3].Value);
            int midi = (oct + 1) * 12 + basePc;
            return midi is >= 21 and <= 108 ? midi : null;
        }

        static float[]? LoadWavAsMono44k(string path, bool resampleTo44k = true)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length < 44 || Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF"
                                      || Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
                    return null;

                int pos = 12;
                int audioFormat = 1, channels = 1, sampleRate = MixSampleRate, bitsPerSample = 16;
                int dataStart = -1, dataLen = 0;

                while (pos + 8 <= bytes.Length)
                {
                    string chunkId = Encoding.ASCII.GetString(bytes, pos, 4);
                    int chunkSize = BitConverter.ToInt32(bytes, pos + 4);
                    int body = pos + 8;
                    if (body + chunkSize > bytes.Length) chunkSize = bytes.Length - body;

                    if (chunkId == "fmt " && chunkSize >= 16)
                    {
                        audioFormat = BitConverter.ToInt16(bytes, body);
                        channels = BitConverter.ToInt16(bytes, body + 2);
                        sampleRate = BitConverter.ToInt32(bytes, body + 4);
                        bitsPerSample = BitConverter.ToInt16(bytes, body + 14);
                    }
                    else if (chunkId == "data")
                    {
                        dataStart = body;
                        dataLen = chunkSize;
                        break;
                    }
                    pos = body + chunkSize + (chunkSize & 1);
                }

                if (dataStart < 0 || channels <= 0 || sampleRate <= 0) return null;
                int bytesPerSample = bitsPerSample / 8;
                int frameBytes = bytesPerSample * channels;
                if (frameBytes <= 0) return null;

                int frameCount = dataLen / frameBytes;
                float[] mono = new float[frameCount];

                for (int f = 0; f < frameCount; f++)
                {
                    float sum = 0f;
                    int fOff = dataStart + f * frameBytes;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        int off = fOff + ch * bytesPerSample;
                        float s = 0f;
                        if (audioFormat == 3 && bitsPerSample == 32)
                            s = BitConverter.ToSingle(bytes, off);
                        else if (audioFormat == 1 && bitsPerSample == 16)
                            s = BitConverter.ToInt16(bytes, off) / 32768f;
                        else if (audioFormat == 1 && bitsPerSample == 24)
                        {
                            int v = bytes[off] | (bytes[off + 1] << 8) | ((sbyte)bytes[off + 2] << 16);
                            s = v / 8388608f;
                        }
                        else if (audioFormat == 1 && bitsPerSample == 32)
                            s = BitConverter.ToInt32(bytes, off) / 2147483648f;
                        sum += s;
                    }
                    mono[f] = sum / channels;
                }

                if (!resampleTo44k || sampleRate == MixSampleRate) return mono;

                double ratio = sampleRate / (double)MixSampleRate;
                int outLen = Math.Max(1, (int)(frameCount / ratio));
                float[] resampled = new float[outLen];
                for (int i = 0; i < outLen; i++)
                {
                    double u = i * ratio;
                    int i0 = (int)u;
                    int i1 = Math.Min(frameCount - 1, i0 + 1);
                    float frac = (float)(u - i0);
                    resampled[i] = mono[i0] * (1f - frac) + mono[i1] * frac;
                }
                return resampled;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Samples] Skipped {Path.GetFileName(path)}: {ex.Message}");
                return null;
            }
        }

        // ---------------- Procedural Drum Hits (EDM-style, used when no samples are supplied) ----------------
        static float WhiteNoise(Random rng) => (float)(rng.NextDouble() * 2.0 - 1.0);

        /// <summary>Layered kick: pitch-swept sine body + sub tail + filtered click, saturated and clipped.</summary>
        static float[] SynthKick()
        {
            int n = (int)(MixSampleRate * 0.48f);
            float[] buf = new float[n];
            var rng = new Random(7);
            var clickHp = new SvfFilter(); clickHp.Set(2600f, 0.8f);
            const float fStart = 230f, fEnd = 47f, tauF = 0.024f;
            float phase = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float f = fEnd + (fStart - fEnd) * MathF.Exp(-t / tauF);
                phase += MathF.Tau * f / MixSampleRate;

                // Short hold then exponential decay keeps the punch, then a softer sub tail
                float bodyEnv = t < 0.012f ? 1f : MathF.Exp(-(t - 0.012f) / 0.17f);
                float body = MathF.Sin(phase) * bodyEnv;

                float click = clickHp.ProcessHigh(WhiteNoise(rng)) * MathF.Exp(-t / 0.0035f) * 0.55f;
                float knock = MathF.Sin(MathF.Tau * 1650f * t) * MathF.Exp(-t / 0.006f) * 0.25f;

                float fadeOut = i > n - 600 ? (n - i) / 600f : 1f;
                buf[i] = MathF.Tanh((body * 1.9f + click + knock) * 1.2f) * 0.92f * fadeOut;
            }
            return buf;
        }

        /// <summary>Snare: two tuned shell modes + band-limited noise with a crisp top.</summary>
        static float[] SynthSnare(Random rng)
        {
            int n = (int)(MixSampleRate * 0.30f);
            float[] buf = new float[n];
            var hp = new SvfFilter(); hp.Set(1800f, 0.7f);
            var lp = new SvfFilter(); lp.Set(9500f, 0.7f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float pitchDrop = 1f + 0.35f * MathF.Exp(-t / 0.012f);
                float shell = (MathF.Sin(MathF.Tau * 190f * pitchDrop * t) * 0.8f
                             + MathF.Sin(MathF.Tau * 330f * pitchDrop * t) * 0.45f) * MathF.Exp(-t / 0.05f);
                float noise = lp.ProcessLow(hp.ProcessHigh(WhiteNoise(rng))) * (MathF.Exp(-t / 0.13f) * 0.9f + MathF.Exp(-t / 0.012f) * 0.6f);
                buf[i] = MathF.Tanh((shell * 0.75f + noise * 1.1f) * 1.5f) * 0.72f;
            }
            return buf;
        }

        /// <summary>Clap: three quick band-passed noise bursts followed by a short diffuse tail.</summary>
        static float[] SynthClap(Random rng)
        {
            int n = (int)(MixSampleRate * 0.36f);
            float[] buf = new float[n];
            var hp = new SvfFilter(); hp.Set(900f, 1.1f);
            var lp = new SvfFilter(); lp.Set(3800f, 1.1f);
            float[] burstAt = { 0f, 0.009f, 0.019f, 0.030f };
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float env = 0f;
                for (int b = 0; b < burstAt.Length; b++)
                {
                    float tb = t - burstAt[b];
                    if (tb < 0f) continue;
                    env += b < burstAt.Length - 1 ? MathF.Exp(-tb / 0.0045f) : MathF.Exp(-tb / 0.11f) * 0.9f;
                }
                float s = lp.ProcessLow(hp.ProcessHigh(WhiteNoise(rng))) * env;
                buf[i] = MathF.Tanh(s * 1.8f) * 0.70f;
            }
            return buf;
        }

        /// <summary>808-style metallic hat: six detuned square partials, high-passed noise, exponential decay.</summary>
        static float[] SynthHat(float decaySec, Random rng)
        {
            int n = (int)(MixSampleRate * Math.Min(0.6f, decaySec * 5f));
            float[] buf = new float[n];
            float[] freqs = { 263f, 400f, 421f, 474f, 587f, 845f };
            float[] ph = new float[freqs.Length];
            var hp = new SvfFilter(); hp.Set(7200f, 0.9f);
            var hp2 = new SvfFilter(); hp2.Set(6000f, 0.7f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float metal = 0f;
                for (int k = 0; k < freqs.Length; k++)
                {
                    ph[k] += freqs[k] * 2.4f / MixSampleRate;
                    if (ph[k] >= 1f) ph[k] -= 1f;
                    metal += ph[k] < 0.5f ? 1f : -1f;
                }
                float s = hp.ProcessHigh(metal * 0.16f) * 0.55f + hp2.ProcessHigh(WhiteNoise(rng)) * 0.6f;
                float env = MathF.Exp(-t / decaySec);
                float fadeOut = i > n - 200 ? (n - i) / 200f : 1f;
                buf[i] = s * env * 0.40f * fadeOut;
            }
            return buf;
        }

        static float[] SynthRim()
        {
            int n = (int)(MixSampleRate * 0.05f);
            float[] buf = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float env = MathF.Exp(-t / 0.008f);
                buf[i] = MathF.Tanh((MathF.Sin(MathF.Tau * 1050f * t) * 0.7f + MathF.Sin(MathF.Tau * 2480f * t) * 0.35f) * 1.4f) * env * 0.6f;
            }
            return buf;
        }

        /// <summary>Crash: long high-passed noise wash with a metallic shimmer.</summary>
        static float[] SynthCrash(Random rng)
        {
            int n = (int)(MixSampleRate * 2.2f);
            float[] buf = new float[n];
            var hp = new SvfFilter(); hp.Set(4200f, 0.7f);
            float[] freqs = { 3150f, 4370f, 5210f, 6630f };
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float shimmer = 0f;
                foreach (float f in freqs) shimmer += MathF.Sin(MathF.Tau * f * t + 3f * MathF.Sin(MathF.Tau * f * 0.37f * t));
                float env = MathF.Exp(-t / 0.65f) * (1f - MathF.Exp(-t / 0.002f));
                float fadeOut = i > n - 2000 ? (n - i) / 2000f : 1f;
                buf[i] = (hp.ProcessHigh(WhiteNoise(rng)) * 0.8f + shimmer * 0.05f) * env * 0.42f * fadeOut;
            }
            return buf;
        }

        /// <summary>White-noise riser: band sweeps upward and swells into the downbeat.</summary>
        static void RenderRiser(float[] outL, float[] outR, int startIdx, int lengthSamples, float gain, Random rng)
        {
            var lpL = new SvfFilter(); var lpR = new SvfFilter();
            var hpL = new SvfFilter(); var hpR = new SvfFilter();
            for (int k = 0; k < lengthSamples; k++)
            {
                int idx = startIdx + k;
                if (idx >= outL.Length) break;
                float x = k / (float)Math.Max(1, lengthSamples); // 0 -> 1
                if ((k & 31) == 0)
                {
                    float fc = 350f * MathF.Pow(30f, x);          // 350 Hz -> ~10 kHz
                    lpL.Set(fc * 1.6f, 1.6f); lpR.Set(fc * 1.7f, 1.6f);
                    hpL.Set(fc * 0.5f, 0.8f); hpR.Set(fc * 0.48f, 0.8f);
                }
                if (idx < 0) continue;
                float env = x * x * gain;
                float nL = lpL.ProcessLow(hpL.ProcessHigh(WhiteNoise(rng)));
                float nR = lpR.ProcessLow(hpR.ProcessHigh(WhiteNoise(rng)));
                outL[idx] += nL * env;
                outR[idx] += nR * env;
            }
        }

        /// <summary>Downbeat impact: sub boom pitch-drop + noise burst.</summary>
        static void RenderImpact(float[] outL, float[] outR, int startIdx, float gain, Random rng)
        {
            int n = (int)(MixSampleRate * 1.6f);
            var lp = new SvfFilter(); lp.Set(2400f, 0.7f);
            float phase = 0f;
            for (int k = 0; k < n; k++)
            {
                int idx = startIdx + k;
                if (idx >= outL.Length) break;
                float t = k / (float)MixSampleRate;
                phase += MathF.Tau * (34f + 70f * MathF.Exp(-t / 0.09f)) / MixSampleRate;
                if (idx < 0) continue;
                float boom = MathF.Sin(phase) * MathF.Exp(-t / 0.45f);
                float burst = lp.ProcessLow(WhiteNoise(rng)) * MathF.Exp(-t / 0.08f) * 0.5f;
                float s = MathF.Tanh((boom + burst) * 1.4f) * gain;
                outL[idx] += s;
                outR[idx] += s;
            }
        }


        // =====================================================================
        //  Genre drum kits: tuned kicks, round-robin variations, tops and percussion
        // =====================================================================
        record DrumKit(string Id, float KickStartHz, float KickDecay, float KickClick, float KickDrive,
                       float SnareTone, float SnareDecay, float ClapTail, float HatBright);

        /// <summary>Kit voicing per groove family. Kicks are tuned to the key so kick and sub never fight.</summary>
        static DrumKit KitFor(GrooveDef g) => GrooveStyleId(g) switch
        {
            "edm_4otfloor" or "bass_house" or "prog_house" => new("house", 250f, 0.17f, 0.55f, 1.35f, 1.00f, 0.13f, 0.16f, 1.00f),
            "hard_4floor"                                    => new("festival", 290f, 0.24f, 0.75f, 1.90f, 1.05f, 0.15f, 0.22f, 1.05f),
            "riddim_liquid" or "liquid_half" or "adv_halftime" => new("halftime", 230f, 0.32f, 0.45f, 1.45f, 0.92f, 0.20f, 0.24f, 0.95f),
            "dnb_liquid" or "adv_break"                      => new("dnb", 300f, 0.11f, 0.70f, 1.30f, 1.12f, 0.12f, 0.14f, 1.10f),
            "ukg_2step"                                      => new("garage", 240f, 0.15f, 0.50f, 1.25f, 1.08f, 0.11f, 0.15f, 1.05f),
            "chill_lofi"                                     => new("lofi", 200f, 0.15f, 0.25f, 1.10f, 0.90f, 0.12f, 0.12f, 0.75f),
            "amapiano"                                       => new("amapiano", 195f, 0.14f, 0.22f, 1.15f, 0.95f, 0.11f, 0.14f, 0.85f),
            "dembow"                                         => new("dembow", 230f, 0.16f, 0.45f, 1.30f, 1.02f, 0.12f, 0.14f, 0.95f),
            "afro_swing"                                     => new("afro",   215f, 0.15f, 0.35f, 1.20f, 0.98f, 0.11f, 0.14f, 0.88f),
            "boom_bap"                                       => new("boombap", 180f, 0.22f, 0.30f, 1.40f, 0.86f, 0.14f, 0.12f, 0.70f),
            "neo_soul"                                       => new("neosoul", 190f, 0.17f, 0.22f, 1.10f, 0.92f, 0.12f, 0.13f, 0.72f),
            "bossa_nova"                                     => new("bossa",  170f, 0.12f, 0.15f, 1.00f, 1.00f, 0.08f, 0.10f, 0.80f),
            "bedroom_pop"                                    => new("bedroom", 200f, 0.15f, 0.28f, 1.10f, 0.94f, 0.15f, 0.14f, 0.78f),
            "hardstyle"                                      => new("hardstyle", 320f, 0.30f, 0.85f, 2.40f, 1.05f, 0.15f, 0.24f, 1.08f),
            "deep_dubstep"                                   => new("deepdub", 210f, 0.30f, 0.35f, 1.30f, 0.88f, 0.22f, 0.26f, 0.85f),
            "afrobeats"                                      => new("afrobeats", 205f, 0.15f, 0.32f, 1.15f, 1.00f, 0.10f, 0.13f, 0.90f),
            "ambient_cinematic"                              => new("ambient", 160f, 0.24f, 0.10f, 1.00f, 0.85f, 0.20f, 0.20f, 0.60f),
            "funk_pocket"                                    => new("funk",   220f, 0.13f, 0.40f, 1.15f, 1.08f, 0.12f, 0.12f, 0.95f),
            "chill_ukg"                                      => new("chillgarage", 230f, 0.15f, 0.40f, 1.15f, 1.04f, 0.11f, 0.15f, 0.92f),
            _                                                => new("pop", 240f, 0.16f, 0.45f, 1.25f, 1.00f, 0.13f, 0.15f, 0.95f),
        };

        /// <summary>Kick fundamental tuned to the tonic (or its fifth) inside 41-62 Hz.</summary>
        static float TunedKickHz(int tonicPc)
        {
            float f = MidiToFreq(24 + tonicPc);      // C1..B1 = 32.7..61.7 Hz
            if (f < 41f) f *= 1.5f;                  // the fifth above keeps it harmonic
            return f;
        }

        static readonly Dictionary<string, float[][]> drumVariantCache = new(StringComparer.Ordinal);
        static readonly object drumVariantLock = new();

        // Map either a specific groove+slot ("riddim_liquid:Clap"), a kit+slot ("halftime:Kick"),
        // a groove ("riddim_liquid"), or a kit family ("house", "halftime", "dnb", "garage", "lofi", "festival", "pop")
        // to allowed subfolder names or filename keywords (case-insensitive).
        static readonly Dictionary<string, string[]> GrooveDrumTags = new(StringComparer.OrdinalIgnoreCase)
        {
            // Groove-specific overrides (take priority over kit family rules)
            ["riddim_liquid"]      = new[] { "tight", "riddim", "bright", "dubstep", "halftime" },
            ["riddim_liquid:Clap"] = new[] { "riddim", "dubstep", "big_clap", "stadium", "thin", "essential", "wapfm"  },
            ["dembow"]             = new[] { "dembow", "moombah", "reggaeton", "latin", "pop" },
            ["afro_swing"]         = new[] { "soft", "afro", "lofi", "acoustic", "rim" },

            // Kit-family defaults (matches KitFor(g).Id)
            ["house"]              = new[] { "tight", "edm", "club" },
            ["festival"]           = new[] { "festival", "hardstyle", "edm", "big" },
            ["halftime"]           = new[] { "halftime", "dubstep", "riddim", "trap" },
            ["dnb"]                = new[] { "dnb", "break", "jungle" },
            ["garage"]             = new[] { "tight", "soft", "essential", "wapfm", "ukg", "garage", "2step", "house" },
            ["lofi"]               = new[] { "soft", "lofi", "chill", "acoustic", "boombap" },
            ["pop"]                = new[] { "tight", "pop", "acoustic", "house" },
            ["amapiano"]           = new[] { "soft", "amapiano", "afro", "lofi", "house" },
            ["boombap"]            = new[] { "boombap", "lofi", "dusty", "vinyl", "soft" },
            ["neosoul"]            = new[] { "soft", "neosoul", "rnb", "lofi", "acoustic" },
            ["bossa"]              = new[] { "acoustic", "brush", "latin", "soft", "jazz" },
            ["bedroom"]            = new[] { "soft", "lofi", "indie", "acoustic", "chill" },
            ["hardstyle"]          = new[] { "hardstyle", "festival", "edm", "big" },
            ["deepdub"]            = new[] { "dubstep", "deep", "halftime", "riddim" },
            ["afrobeats"]          = new[] { "afro", "afrobeats", "soft", "rim" },
            ["ambient"]            = new[] { "soft", "acoustic", "brush", "chill" },
            ["funk"]               = new[] { "funk", "tight", "acoustic", "pop" },
            ["chillgarage"]        = new[] { "soft", "ukg", "garage", "2step", "essential" },
        };

        // Control whether a slot locks strictly to 1 sample, or occasionally picks 2 for variation.
        static (int maxSamples, double secondChance) UserTakePolicy(string slot) => slot switch
        {
            "HatClosed" or "Shaker" => (2, 0.45), // 45% chance to pair 2 hats/shakers for subtle groove variation
            "Clap"                  => (2, 0.4), // 25% chance to pair 2 claps (pairs nicely with stereo Haas StampClap)
            _                       => (1, 0.00), // Kick, Snare, Crash, Rim, Ride, HatOpen stay locked to 1 sample
        };

        static string[]? ResolveDrumTags(string slot, GrooveDef g, DrumKit kit)
        {
            string style = GrooveStyleId(g);
            if (GrooveDrumTags.TryGetValue($"{g.Id}:{slot}", out var gs)) return gs;
            if (GrooveDrumTags.TryGetValue($"{style}:{slot}", out var ss)) return ss;
            if (GrooveDrumTags.TryGetValue($"{kit.Id}:{slot}", out var ks)) return ks;
            if (GrooveDrumTags.TryGetValue(g.Id, out var gr)) return gr;
            if (GrooveDrumTags.TryGetValue(style, out var sr)) return sr;
            if (GrooveDrumTags.TryGetValue(kit.Id, out var kr)) return kr;
            return null;
        }

        static List<DrumSample> FilterDrumPool(string slot, GrooveDef g, DrumKit kit)
        {
            EnsureDrumSamplesLoaded();
            if (!drumSamples.TryGetValue(slot, out var all) || all.Count == 0)
                return new List<DrumSample>();

            string[]? tags = ResolveDrumTags(slot, g, kit);
            if (tags is { Length: > 0 })
            {
                bool Matches(DrumSample s) => tags.Any(tag =>
                    s.Folder.Contains(tag, StringComparison.OrdinalIgnoreCase) ||
                    s.Name.Contains(tag, StringComparison.OrdinalIgnoreCase));

                var matched = all.Where(Matches).ToList();
                if (matched.Count > 0) return matched;

                // Fallback 1: generic samples sitting directly in Assets/PracticeSamples/<Slot>/
                var rootOnly = all.Where(s => string.IsNullOrEmpty(s.Folder)).ToList();
                if (rootOnly.Count > 0) return rootOnly;
            }

            return all;
        }

        static float[][]? PickUserDrumTakes(string slot, GrooveDef g, DrumKit kit, Random rng)
        {
            var pool = FilterDrumPool(slot, g, kit);
            if (pool.Count == 0) return null;

            var (maxSamples, secondChance) = UserTakePolicy(slot);
            int pickCount = (maxSamples >= 2 && pool.Count >= 2 && rng.NextDouble() < secondChance) ? 2 : 1;

            int firstIdx = rng.Next(pool.Count);
            if (pickCount == 1)
                return new[] { pool[firstIdx].Audio };

            int secondIdx;
            do secondIdx = rng.Next(pool.Count); while (secondIdx == firstIdx);
            return new[] { pool[firstIdx].Audio, pool[secondIdx].Audio };
        }

        /// <summary>Four subtly different takes of a hit so repeated notes never sound copy-pasted.</summary>
        static float[][] DrumVariants(string slot, GrooveDef g, DrumKit kit, float kickHz, Random rng)
        {
            var userTakes = PickUserDrumTakes(slot, g, kit, rng);
            if (userTakes != null) return userTakes;

            string key = $"{slot}:{kit.Id}:{kickHz:F1}";
            lock (drumVariantLock)
            {
                if (drumVariantCache.TryGetValue(key, out var hit)) return hit;
                var list = new float[4][];
                for (int v = 0; v < 4; v++)
                {
                    int seed = 9173 * (v + 1) + slot.Length * 131 + kit.Id.Length * 17;
                    var r = new Random(seed);
                    float j(float amt) => 1f + ((float)r.NextDouble() * 2f - 1f) * amt;
                    list[v] = slot switch
                    {
                        "Kick"      => SynthKickV(kit.KickStartHz * j(0.04f), kickHz * j(0.006f), kit.KickDecay * j(0.06f), kit.KickClick * j(0.15f), kit.KickDrive, r),
                        "Snare"     => SynthSnareV(kit.SnareTone * j(0.03f), kit.SnareDecay * j(0.10f), r),
                        "Clap"      => SynthClapV(kit.ClapTail * j(0.12f), r),
                        "HatClosed" => SynthHatV(0.032f * j(0.18f), kit.HatBright * j(0.05f), r),
                        "HatOpen"   => SynthHatV(0.17f * j(0.12f), kit.HatBright * j(0.04f), r),
                        "Rim"       => SynthRimV(j(0.03f), r),
                        "Shaker"    => SynthShakerV(j(0.15f), r),
                        "CongaHi"   => SynthPercV(330f * j(0.02f), 0.09f, 0.35f, r),
                        "CongaLo"   => SynthPercV(215f * j(0.02f), 0.14f, 0.30f, r),
                        "Tom"       => SynthPercV(140f * j(0.02f), 0.22f, 0.12f, r),
                        "Crash"     => SynthCrash(r),
                        _           => SynthHatV(0.03f, 1f, r)
                    };
                    NormalizePeak(list[v], slot switch { "Kick" => 0.95f, "Crash" => 0.55f, "Shaker" => 0.45f, "HatClosed" or "HatOpen" => 0.50f, _ => 0.85f });
                }
                drumVariantCache[key] = list;
                return list;
            }
        }

        static void NormalizePeak(float[] buf, float target)
        {
            float pk = 0f;
            foreach (float s in buf) pk = Math.Max(pk, MathF.Abs(s));
            if (pk < 1e-6f) return;
            float gn = target / pk;
            for (int i = 0; i < buf.Length; i++) buf[i] *= gn;
        }

        /// <summary>Picks a different take each hit (never the same one twice in a row).</summary>
        sealed class RoundRobin
        {
            readonly float[][] takes; readonly Random r; int last = -1;
            public RoundRobin(float[][] takes, Random r) { this.takes = takes; this.r = r; }
            public float[] Next()
            {
                if (takes.Length == 1) return takes[0];
                int i;
                do i = r.Next(takes.Length); while (i == last);
                last = i;
                return takes[i];
            }
        }

        static float[] SynthKickV(float fStart, float fEnd, float bodyDecay, float click, float drive, Random rng)
        {
            int n = (int)(MixSampleRate * Math.Min(0.95f, bodyDecay * 3.4f + 0.06f));
            float[] buf = new float[n];
            var clickHp = new SvfFilter(); clickHp.Set(3200f, 0.8f);
            var clickLp = new SvfFilter(); clickLp.Set(9000f, 0.7f);
            float phase = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                // Two-stage pitch drop: a fast "beater" chirp then the body glide down to the tuned fundamental
                float f = fEnd + (fStart - fEnd) * MathF.Exp(-t / 0.030f) + 700f * MathF.Exp(-t / 0.0016f);
                phase += MathF.Tau * f / MixSampleRate;
                float att = Math.Min(1f, t / 0.0006f);
                float bodyEnv = att * (t < 0.008f ? 1f : MathF.Exp(-(t - 0.008f) / bodyDecay));
                float body = MathF.Sin(phase) * bodyEnv;
                float clk = clickLp.ProcessLow(clickHp.ProcessHigh(WhiteNoise(rng))) * MathF.Exp(-t / 0.0028f) * click;
                float fade = i > n - 800 ? (n - i) / 800f : 1f;
                buf[i] = MathF.Tanh(body * drive * 1.4f + clk) * fade;
            }
            return buf;
        }

        static float[] SynthSnareV(float tone, float decay, Random rng)
        {
            int n = (int)(MixSampleRate * Math.Min(0.6f, decay * 3.2f));
            float[] buf = new float[n];
            var hp = new SvfFilter(); hp.Set(1400f, 0.7f);
            var lp = new SvfFilter(); lp.Set(10500f, 0.7f);
            var snapHp = new SvfFilter(); snapHp.Set(4500f, 0.9f);
            float p1 = 0f, p2 = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float drop = 1f + 0.45f * MathF.Exp(-t / 0.010f);
                p1 += MathF.Tau * 185f * tone * drop / MixSampleRate;
                p2 += MathF.Tau * 305f * tone * drop / MixSampleRate;
                float shell = (MathF.Sin(p1) * 0.85f + MathF.Sin(p2) * 0.40f) * MathF.Exp(-t / 0.055f);
                float w = WhiteNoise(rng);
                float wires = lp.ProcessLow(hp.ProcessHigh(w)) * MathF.Exp(-t / decay);
                float snap = snapHp.ProcessHigh(w) * MathF.Exp(-t / 0.004f) * 0.8f;
                float fade = i > n - 400 ? (n - i) / 400f : 1f;
                buf[i] = MathF.Tanh((shell * 0.8f + wires * 1.05f + snap) * 1.6f) * fade;
            }
            return buf;
        }

        static float[] SynthClapV(float tail, Random rng)
        {
            int n = (int)(MixSampleRate * Math.Min(0.7f, tail * 3.2f + 0.05f));
            float[] buf = new float[n];
            var bp = new SvfFilter(); bp.Set(1150f + (float)rng.NextDouble() * 350f, 1.3f);
            var hp = new SvfFilter(); hp.Set(700f, 0.7f);
            float[] bursts = { 0f, 0.0075f + (float)rng.NextDouble() * 0.003f, 0.0165f + (float)rng.NextDouble() * 0.004f, 0.026f + (float)rng.NextDouble() * 0.005f };
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float env = 0f;
                for (int b = 0; b < bursts.Length; b++)
                {
                    float tb = t - bursts[b];
                    if (tb < 0f) continue;
                    env += b < bursts.Length - 1 ? MathF.Exp(-tb / 0.0042f) * (0.8f + 0.1f * b) : MathF.Exp(-tb / tail);
                }
                float x = hp.ProcessHigh(WhiteNoise(rng));
                float s = bp.ProcessBand(x) * 1.6f + x * 0.25f;
                float fade = i > n - 400 ? (n - i) / 400f : 1f;
                buf[i] = MathF.Tanh(s * env * 1.6f) * fade;
            }
            return buf;
        }

        static float[] SynthHatV(float decaySec, float bright, Random rng)
        {
            int n = (int)(MixSampleRate * Math.Min(0.7f, decaySec * 5f + 0.01f));
            float[] buf = new float[n];
            float[] freqs = { 263f, 400f, 421f, 474f, 587f, 845f };
            float[] ph = new float[freqs.Length];
            for (int k = 0; k < ph.Length; k++) ph[k] = (float)rng.NextDouble();
            var hp = new SvfFilter(); hp.Set(7000f * bright, 0.9f);
            var hp2 = new SvfFilter(); hp2.Set(8200f * bright, 0.7f);
            var lp = new SvfFilter(); lp.Set(15500f, 0.7f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float metal = 0f;
                for (int k = 0; k < freqs.Length; k++)
                {
                    ph[k] += freqs[k] * 2.6f * bright / MixSampleRate;
                    if (ph[k] >= 1f) ph[k] -= 1f;
                    metal += ph[k] < 0.5f ? 1f : -1f;
                }
                float s = hp.ProcessHigh(metal * 0.16f) * 0.5f + hp2.ProcessHigh(WhiteNoise(rng)) * 0.65f;
                float env = MathF.Exp(-t / decaySec) * Math.Min(1f, t / 0.0004f);
                float fade = i > n - 300 ? (n - i) / 300f : 1f;
                buf[i] = lp.ProcessLow(s) * env * fade;
            }
            return buf;
        }

        static float[] SynthRimV(float tone, Random rng)
        {
            int n = (int)(MixSampleRate * 0.06f);
            float[] buf = new float[n];
            var bp = new SvfFilter(); bp.Set(1700f * tone, 2.5f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float env = MathF.Exp(-t / 0.009f);
                float body = MathF.Sin(MathF.Tau * 1050f * tone * t) * 0.7f + MathF.Sin(MathF.Tau * 2480f * tone * t) * 0.3f;
                float click = bp.ProcessBand(WhiteNoise(rng)) * MathF.Exp(-t / 0.002f);
                buf[i] = MathF.Tanh((body + click) * 1.4f) * env;
            }
            return buf;
        }

        /// <summary>Brush slap: a grainy burst of wire noise with a soft 4 ms attack and a little drum-head body.</summary>
        static float[] SynthBrushSlap(float tone, Random rng)
        {
            int n = (int)(0.32f * MixSampleRate);
            float[] buf = new float[n];
            var bp = new SvfFilter(); bp.Set(2500f * tone, 0.65f);
            var lp = new SvfFilter(); lp.Set(6500f, 0.7f);
            var head = new SvfFilter(); head.Set(185f * tone, 3.2f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float env = Math.Min(1f, t / 0.004f) * (0.72f * MathF.Exp(-t / 0.045f) + 0.28f * MathF.Exp(-t / 0.15f));
                // Bristles hit the head at slightly different moments, so the noise is grainy rather than smooth
                float grain = rng.NextDouble() < 0.35 ? WhiteNoise(rng) : WhiteNoise(rng) * 0.35f;
                float wires = lp.ProcessLow(bp.ProcessBand(grain)) * env;
                float body = head.ProcessBand(t < 0.004f ? WhiteNoise(rng) : 0f) * MathF.Exp(-t / 0.07f);
                buf[i] = wires * 1.5f + body * 0.9f;
            }
            NormalizePeak(buf, 0.75f);
            return buf;
        }

        /// <summary>Brush sweep: a circular stir across the head, band-passed noise that swells and fades.</summary>
        static float[] SynthBrushSweep(float lenSec, Random rng)
        {
            int n = Math.Max(1, (int)(lenSec * MixSampleRate));
            float[] buf = new float[n];
            var bp = new SvfFilter();
            var lp = new SvfFilter(); lp.Set(6000f, 0.7f);
            for (int i = 0; i < n; i++)
            {
                float x = i / (float)n;
                if ((i & 31) == 0) bp.Set(2400f + 1300f * MathF.Sin(MathF.PI * x), 0.8f);
                float env = MathF.Pow(Math.Max(0f, MathF.Sin(MathF.PI * Math.Min(1f, x * 1.08f))), 1.4f) * (0.85f + 0.15f * MathF.Sin(MathF.Tau * 2f * x));
                buf[i] = lp.ProcessLow(bp.ProcessBand(WhiteNoise(rng))) * env;
            }
            NormalizePeak(buf, 0.5f);
            return buf;
        }

        /// <summary>Shaker: two grains of band-passed noise (forward + back motion) with a soft attack.</summary>
        static float[] SynthShakerV(float len, Random rng)
        {
            int n = (int)(MixSampleRate * 0.09f * len);
            float[] buf = new float[n];
            var bp = new SvfFilter(); bp.Set(7600f + (float)rng.NextDouble() * 1400f, 1.1f);
            var hp = new SvfFilter(); hp.Set(4800f, 0.7f);
            float second = 0.012f + (float)rng.NextDouble() * 0.006f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float g1 = Math.Min(1f, t / 0.005f) * MathF.Exp(-t / 0.020f);
                float t2 = t - second;
                float g2 = t2 > 0f ? Math.Min(1f, t2 / 0.004f) * MathF.Exp(-t2 / 0.028f) * 0.7f : 0f;
                float fade = i > n - 200 ? (n - i) / 200f : 1f;
                buf[i] = bp.ProcessBand(hp.ProcessHigh(WhiteNoise(rng))) * (g1 + g2) * fade;
            }
            return buf;
        }

        /// <summary>Hand percussion / tom: pitched membrane with a pitch drop and a noise slap.</summary>
        // =====================================================================
        //  Ride cymbal (its own voice) and pitched hand percussion
        // =====================================================================
        static readonly Dictionary<string, float[][]> rideCache = new();
        static readonly object rideLock = new();

        /// <summary>
        /// Synth ride: a cloud of inharmonic metal partials (short "ping" up top, a longer wash in the middle) over
        /// band-passed noise. Bell takes lean on the lower, longer partials for the clear "ting" of the cup.
        /// Takes are cached and end with a 10 ms fade so long tails never click.
        /// </summary>
        static float[][] RideVariants(float bright)
        {
            string key = $"{bright:F2}";
            lock (rideLock)
            {
                if (rideCache.TryGetValue(key, out var hit)) return hit;
                var list = new float[4][];
                for (int v = 0; v < 4; v++)
                {
                    bool bell = v == 3;
                    var r = new Random(4421 * (v + 3));
                    int n = (int)(MixSampleRate * (bell ? 1.7f : 1.5f));
                    var buf = new float[n];
                    int np = 22;
                    var fr = new float[np]; var amp = new float[np]; var dec = new float[np]; var ph = new double[np];
                    for (int k = 0; k < np; k++)
                    {
                        // Spread geometrically from ~420 Hz (bell) / 2.3 kHz (bow) up to ~9 kHz, with random detune
                        float lo = bell ? 420f : 2300f;
                        float f = lo * MathF.Pow(9000f / lo, k / (float)(np - 1)) * (1f + ((float)r.NextDouble() - 0.5f) * 0.06f);
                        fr[k] = f * (0.92f + 0.16f * bright);
                        amp[k] = (bell ? MathF.Pow(1f - k / (float)np, 1.4f) : 0.55f + 0.45f * (float)r.NextDouble()) / np;
                        dec[k] = (bell ? 1.1f : 0.9f) * MathF.Pow(1500f / f, 0.45f) * (0.8f + 0.4f * (float)r.NextDouble());
                        ph[k] = r.NextDouble();
                    }
                    var hp = new SvfFilter(); hp.Set(5200f, 0.7f);
                    float lpState = 0f;
                    for (int i = 0; i < n; i++)
                    {
                        float t = i / (float)MixSampleRate;
                        float metal = 0f;
                        for (int k = 0; k < np; k++)
                        {
                            ph[k] += fr[k] / MixSampleRate; if (ph[k] >= 1.0) ph[k] -= 1.0;
                            metal += amp[k] * MathF.Sin((float)(ph[k] * Math.Tau)) * MathF.Exp(-t / dec[k]);
                        }
                        float nz = hp.ProcessHigh(WhiteNoise(r));
                        lpState += 0.55f * (nz - lpState);
                        float wash = lpState * (0.10f * MathF.Exp(-t / 0.55f) + 0.30f * MathF.Exp(-t / 0.012f));
                        float s = metal * (bell ? 3.2f : 2.4f) + wash * (bell ? 0.4f : 1f);
                        float fade = i > n - 441 ? (n - i) / 441f : 1f;
                        buf[i] = MathF.Tanh(s * 1.3f) * fade;
                    }
                    NormalizePeak(buf, bell ? 0.55f : 0.50f);
                    list[v] = buf;
                }
                rideCache[key] = list;
                return list;
            }
        }

        static readonly Dictionary<string, float[][]> tunedPercCache = new();
        static readonly object tunedPercLock = new();

        /// <summary>Rough fundamental of a one-shot by autocorrelation (50-1000 Hz); 0 if no clear pitch.</summary>
        static float EstimatePitchHz(float[] x)
        {
            int start = Math.Min(x.Length - 1, MixSampleRate / 100), len = Math.Min(4096, x.Length - start);
            if (len < 1024) return 0f;
            int minLag = MixSampleRate / 1000, maxLag = Math.Min(len / 2, MixSampleRate / 50);
            double e0 = 0; for (int i = 0; i < len; i++) e0 += x[start + i] * (double)x[start + i];
            if (e0 < 1e-9) return 0f;
            double best = 0; int bestLag = 0;
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                double c = 0; for (int i = 0; i + lag < len; i++) c += x[start + i] * (double)x[start + i + lag];
                if (c > best) { best = c; bestLag = lag; }
            }
            return best / e0 > 0.35 && bestLag > 0 ? MixSampleRate / (float)bestLag : 0f;
        }

        static float[] ResampleBy(float[] x, float ratio)
        {
            int n = (int)(x.Length / ratio);
            var y = new float[n];
            for (int i = 0; i < n; i++)
            {
                double pos = i * (double)ratio; int i0 = (int)pos; float fr = (float)(pos - i0);
                float a = x[Math.Min(i0, x.Length - 1)], b = x[Math.Min(i0 + 1, x.Length - 1)];
                y[i] = a + (b - a) * fr;
            }
            for (int i = Math.Max(0, n - 441); i < n; i++) y[i] *= (n - i) / 441f;
            return y;
        }

        /// <summary>
        /// Conga / tom takes tuned to an exact MIDI pitch. Synth drums are built at that pitch; user samples
        /// (if any) are re-pitched from their measured fundamental, within an octave either way.
        /// </summary>
        static float[][] TunedPercTakes(string slot, int midi, float[][]? userTakes)
        {
            string key = $"{slot}:{midi}:{(userTakes == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(userTakes[0]))}";
            lock (tunedPercLock)
            {
                if (tunedPercCache.TryGetValue(key, out var hit)) return hit;
                float hz = MidiToFreq(midi);
                float[][] list;
                if (userTakes != null)
                {
                    list = userTakes.Select(t =>
                    {
                        float f0 = EstimatePitchHz(t);
                        return f0 > 0f ? ResampleBy(t, Math.Clamp(hz / f0, 0.5f, 2f)) : t;
                    }).ToArray();
                }
                else
                {
                    list = new float[3][];
                    for (int v = 0; v < 3; v++)
                    {
                        var r = new Random(7907 * (v + 1) + midi * 31 + slot.Length);
                        float j = 1f + ((float)r.NextDouble() - 0.5f) * 0.006f; // within ~5 cents: varied but in tune
                        list[v] = slot switch
                        {
                            "CongaHi" => SynthPercV(hz * j, 0.09f, 0.35f, r),
                            "CongaLo" => SynthPercV(hz * j, 0.14f, 0.30f, r),
                            _         => SynthPercV(hz * j, 0.20f + 0.004f * Math.Max(0, 55 - midi), 0.12f, r),
                        };
                        NormalizePeak(list[v], 0.85f);
                    }
                }
                tunedPercCache[key] = list;
                return list;
            }
        }

        static float[] SynthPercV(float freq, float decay, float slap, Random rng)
        {
            int n = (int)(MixSampleRate * Math.Min(0.6f, decay * 4f));
            float[] buf = new float[n];
            var bp = new SvfFilter(); bp.Set(freq * 6f, 1.5f);
            float ph = 0f, ph2 = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)MixSampleRate;
                float f = freq * (1f + 0.5f * MathF.Exp(-t / 0.007f));
                ph += MathF.Tau * f / MixSampleRate;
                ph2 += MathF.Tau * f * 1.59f / MixSampleRate;
                float body = (MathF.Sin(ph) + MathF.Sin(ph2) * 0.25f * MathF.Exp(-t / (decay * 0.4f))) * MathF.Exp(-t / decay);
                float s = bp.ProcessBand(WhiteNoise(rng)) * MathF.Exp(-t / 0.004f) * slap * 3f;
                float fade = i > n - 300 ? (n - i) / 300f : 1f;
                buf[i] = MathF.Tanh((body + s) * 1.2f) * fade;
            }
            return buf;
        }

        /// <summary>Reversed cymbal swell that ends exactly on endIdx (classic "suck" into a drop).</summary>
        static void RenderReverseCrash(float[] outL, float[] outR, float[] crash, int endIdx, int lengthSamples, float gain)
        {
            int len = Math.Min(lengthSamples, crash.Length);
            for (int k = 0; k < len; k++)
            {
                int idx = endIdx - len + k;
                if (idx < 0 || idx >= outL.Length) continue;
                float x = k / (float)len;
                float s = crash[len - 1 - k] * gain * (x < 0.97f ? 1f : (1f - x) / 0.03f);
                outL[idx] += s * 0.9f;
                outR[idx] += s;
            }
        }

        /// <summary>Parallel drum-bus compression + gentle saturation for glue and punch.</summary>
        static void ApplyDrumBus(float[] l, float[] r, float drive)
        {
            float env = 0f;
            float att = MathF.Exp(-1f / (0.006f * MixSampleRate));
            float rel = MathF.Exp(-1f / (0.070f * MixSampleRate));
            const float thresh = 0.18f, ratio = 4f;
            float dc = MathF.Tanh(0f);
            for (int n = 0; n < l.Length; n++)
            {
                float pk = Math.Max(MathF.Abs(l[n]), MathF.Abs(r[n]));
                env = pk > env ? att * env + (1f - att) * pk : rel * env + (1f - rel) * pk;
                float gr = env > thresh ? MathF.Pow(env / thresh, 1f / ratio - 1f) : 1f;
                float cl = l[n] * gr * 2.2f, cr = r[n] * gr * 2.2f;      // squashed copy
                l[n] = MathF.Tanh((l[n] + cl * 0.35f) * drive) / drive * 0.78f - dc;
                r[n] = MathF.Tanh((r[n] + cr * 0.35f) * drive) / drive * 0.78f - dc;
            }
        }

        // =====================================================================
        //  DSP Building Blocks (TPT Resonant SVF, PolyBLEP, Envelopes, Spatial FX)
        // =====================================================================
        struct SvfFilter
        {
            float ic1eq, ic2eq;
            float g, k, a1, a2, a3;

            public void Set(float cutoffHz, float q)
            {
                float fc = Math.Clamp(cutoffHz, 20f, 18000f);
                g = MathF.Tan(MathF.PI * fc / MixSampleRate);
                k = 1f / Math.Clamp(q, 0.5f, 8f);
                a1 = 1f / (1f + g * (g + k));
                a2 = g * a1;
                a3 = g * a2;
            }

            public float ProcessLow(float v0)
            {
                float v3 = v0 - ic2eq;
                float v1 = a1 * ic1eq + a2 * v3;
                float v2 = ic2eq + a2 * ic1eq + a3 * v3;
                ic1eq = 2f * v1 - ic1eq;
                ic2eq = 2f * v2 - ic2eq;
                return v2;
            }

            public float ProcessBand(float v0)
            {
                float v3 = v0 - ic2eq;
                float v1 = a1 * ic1eq + a2 * v3;
                float v2 = ic2eq + a2 * ic1eq + a3 * v3;
                ic1eq = 2f * v1 - ic1eq;
                ic2eq = 2f * v2 - ic2eq;
                return v1;
            }

            public float ProcessHigh(float v0)
            {
                float v3 = v0 - ic2eq;
                float v1 = a1 * ic1eq + a2 * v3;
                float v2 = ic2eq + a2 * ic1eq + a3 * v3;
                ic1eq = 2f * v1 - ic1eq;
                ic2eq = 2f * v2 - ic2eq;
                return v0 - k * v1 - v2;
            }
        }

        static float MidiToFreq(int midi, float detuneCents = 0f) =>
            440f * MathF.Pow(2f, (midi - 69f + detuneCents / 100f) / 12f);

        static float PolyBlep(float u, float du)
        {
            if (u < du) { float x = u / du; return x + x - x * x - 1f; }
            if (u > 1f - du) { float x = (u - 1f) / du; return x * x + x + x + 1f; }
            return 0f;
        }

        static float SawBlep(float u, float du) => (2f * u - 1f) - PolyBlep(u, du);

        static float PulseBlep(float u, float du, float duty = 0.5f)
        {
            float s = u < duty ? 1f : -1f;
            s += PolyBlep(u, du);
            float u2 = u - duty;
            if (u2 < 0f) u2 += 1f;
            s -= PolyBlep(u2, du);
            return s;
        }

        struct FastAdsr
        {
            readonly int attSamples, noteSamples;
            readonly float attStep, decCoef, relCoef, sustain;
            float env;

            public FastAdsr(float noteLen, float attack, float decay, float sustain, float release)
            {
                attSamples = Math.Max(1, (int)(Math.Max(0.001f, attack) * MixSampleRate));
                noteSamples = Math.Max(0, (int)(noteLen * MixSampleRate));
                attStep = 1f / attSamples;
                decCoef = MathF.Exp(-1f / (Math.Max(0.005f, decay) * MixSampleRate));
                relCoef = MathF.Exp(-1f / (Math.Max(0.005f, release) * MixSampleRate));
                this.sustain = sustain;
                env = 0f;
            }

            public float Next(int k)
            {
                if (k < noteSamples)
                {
                    if (k < attSamples) env += attStep;
                    else env = sustain + (env - sustain) * decCoef;
                }
                else
                {
                    env *= relCoef;
                }
                return env;
            }
        }

        static void StampMonoSample(float[] mixL, float[] mixR, float[] sample, int startIdx, float gain, float pan = 0f, int maxSamples = int.MaxValue)
        {
            float angle = (Math.Clamp(pan, -1f, 1f) + 1f) * (MathF.PI * 0.25f);
            float gL = gain * MathF.Cos(angle);
            float gR = gain * MathF.Sin(angle);
            int avail = Math.Min(sample.Length, mixL.Length - startIdx);
            int count = Math.Min(avail, maxSamples);
            if (count <= 0) return;

            const int chokeFade = 264; // ~6 ms click-free choke fade
            bool choking = maxSamples < sample.Length;

            for (int k = 0; k < count; k++)
            {
                int idx = startIdx + k;
                if (idx < 0) continue;
                float s = sample[k];
                if (choking && k > count - chokeFade)
                    s *= (count - k) / (float)chokeFade;
                mixL[idx] += s * gL;
                mixR[idx] += s * gR;
            }
        }

        // ---------------- Bus Spatial FX ----------------
        static void ApplyStereoHighPass(float[] bufL, float[] bufR, float cutoffHz)
        {
            var hpfL = new SvfFilter(); hpfL.Set(cutoffHz, 0.707f);
            var hpfR = new SvfFilter(); hpfR.Set(cutoffHz, 0.707f);
            for (int n = 0; n < bufL.Length; n++)
            {
                bufL[n] = hpfL.ProcessHigh(bufL[n]);
                bufR[n] = hpfR.ProcessHigh(bufR[n]);
            }
        }

        static void ApplyStereoChorus(float[] bufL, float[] bufR, float mix)
        {
            if (mix <= 0.005f) return;
            const int mask = 2047;
            float[] lineL = new float[2048];
            float[] lineR = new float[2048];
            int w = 0;

            float baseDelay = 0.018f * MixSampleRate; // 18 ms
            float depth = 0.0042f * MixSampleRate;    // +/- 4.2 ms
            float rateL = MathF.Tau * 0.55f / MixSampleRate;
            float rateR = MathF.Tau * 0.73f / MixSampleRate;
            float cL = MathF.Cos(rateL), sL = MathF.Sin(rateL), xL = 1f, yL = 0f;
            float cR = MathF.Cos(rateR), sR = MathF.Sin(rateR), xR = MathF.Cos(1.4f), yR = MathF.Sin(1.4f);
            float dryGain = 1f - mix * 0.25f;

            for (int n = 0; n < bufL.Length; n++)
            {
                float inL = bufL[n], inR = bufR[n];
                lineL[w] = inL;
                lineR[w] = inR;

                float dL = baseDelay + yL * depth;
                float dR = baseDelay + yR * depth;

                float rPosL = w - dL; if (rPosL < 0f) rPosL += 2048f;
                int iL0 = (int)rPosL & mask;
                float fL = rPosL - (int)rPosL;
                float wetL = lineL[iL0] * (1f - fL) + lineL[(iL0 + 1) & mask] * fL;

                float rPosR = w - dR; if (rPosR < 0f) rPosR += 2048f;
                int iR0 = (int)rPosR & mask;
                float fR = rPosR - (int)rPosR;
                float wetR = lineR[iR0] * (1f - fR) + lineR[(iR0 + 1) & mask] * fR;

                bufL[n] = inL * dryGain + wetL * mix;
                bufR[n] = inR * dryGain + wetR * mix;

                w = (w + 1) & mask;
                float nxL = xL * cL - yL * sL; yL = xL * sL + yL * cL; xL = nxL;
                float nxR = xR * cR - yR * sR; yR = xR * sR + yR * cR; xR = nxR;

                if ((n & 4095) == 0)
                {
                    float invL = 1f / MathF.Sqrt(xL * xL + yL * yL); xL *= invL; yL *= invL;
                    float invR = 1f / MathF.Sqrt(xR * xR + yR * yR); xR *= invR; yR *= invR;
                }
            }
        }

        static void ApplyPingPongDelay(float[] bufL, float[] bufR, double spb, int bpm, float mix, bool wetOnly = false, double? delayBeatsOverride = null)
        {
            if (mix <= 0.005f) return;
            double delayBeats = delayBeatsOverride ?? (bpm >= 120 ? 0.5 : 0.75);
            int delayLen = Math.Clamp((int)(spb * delayBeats * MixSampleRate), 2205, MixSampleRate * 2);

            float[] dlL = new float[delayLen];
            float[] dlR = new float[delayLen];
            int ptr = 0;

            float fb = wetOnly ? 0.44f : 0.36f;
            float lpL = 0f, lpR = 0f;
            float lpAlpha = 1f - MathF.Exp(-MathF.Tau * 2400f / MixSampleRate);

            for (int n = 0; n < bufL.Length; n++)
            {
                float dryL = bufL[n], dryR = bufR[n];
                float tapL = dlL[ptr], tapR = dlR[ptr];

                lpL += lpAlpha * (tapL - lpL);
                lpR += lpAlpha * (tapR - lpR);

                dlL[ptr] = dryL * 0.70f + dryR * 0.30f + lpR * fb;
                dlR[ptr] = dryR * 0.35f + lpL * fb;

                bufL[n] = (wetOnly ? 0f : dryL) + lpL * mix;
                bufR[n] = (wetOnly ? 0f : dryR) + lpR * mix;

                ptr++;
                if (ptr >= delayLen) ptr = 0;
            }
        }

        static void ApplyMasteringChain(float[] mixL, float[] mixR, int count)
        {
            count = Math.Min(count, mixL.Length);

            // 1. DC blocker + 120 Hz mono-maker + a very light 6.5 kHz air lift
            float prevInL = 0f, prevOutL = 0f, prevInR = 0f, prevOutR = 0f;
            float lowL = 0f, lowR = 0f;
            float airLpL = 0f, airLpR = 0f;
            float lowAlpha = 1f - MathF.Exp(-MathF.Tau * 120f / MixSampleRate);
            float airAlpha = 1f - MathF.Exp(-MathF.Tau * 6500f / MixSampleRate);

            // 2. Stereo-linked glue compressor (2:1, 25 ms attack, 180 ms release): slow enough to let
            //    transients through and just hold the band together
            float env = 0f;
            float att = MathF.Exp(-1f / (0.025f * MixSampleRate));
            float rel = MathF.Exp(-1f / (0.180f * MixSampleRate));
            const float thresh = 0.50f;
            const float invRatio = 1f / 2.0f;
            const float makeup = 1.05f;   // trimmed: drum bus and denser reverb already add density

            for (int n = 0; n < count; n++)
            {
                float xL = mixL[n], xR = mixR[n];
                float dcL = xL - prevInL + 0.995f * prevOutL; prevInL = xL; prevOutL = dcL;
                float dcR = xR - prevInR + 0.995f * prevOutR; prevInR = xR; prevOutR = dcR;

                lowL += lowAlpha * (dcL - lowL);
                lowR += lowAlpha * (dcR - lowR);
                float lowMono = 0.5f * (lowL + lowR);
                float sL = (dcL - lowL) + lowMono;
                float sR = (dcR - lowR) + lowMono;

                airLpL += airAlpha * (sL - airLpL);
                airLpR += airAlpha * (sR - airLpR);
                sL += (sL - airLpL) * 0.06f;
                sR += (sR - airLpR) * 0.06f;

                float peak = Math.Max(MathF.Abs(sL), MathF.Abs(sR));
                env = peak > env ? att * env + (1f - att) * peak : rel * env + (1f - rel) * peak;
                float gain = env > thresh ? MathF.Pow(env / thresh, invRatio - 1f) : 1f;

                mixL[n] = sL * gain * makeup;
                mixR[n] = sR * gain * makeup;
            }

            // 3. Look-ahead brickwall limiter (5 ms) with a soft knee, ceiling about -1.3 dBFS
            ApplyLookaheadLimiter(mixL, mixR, count, ceiling: 0.86f);  // leaves headroom for inter-sample peaks
        }

        static void ApplyLookaheadLimiter(float[] l, float[] r, int count, float ceiling)
        {
            int look = (int)(0.005f * MixSampleRate);
            float[] req = new float[count];
            for (int n = 0; n < count; n++)
            {
                float pk = Math.Max(MathF.Abs(l[n]), MathF.Abs(r[n]));
                req[n] = pk > ceiling ? ceiling / pk : 1f;
            }

            // Sliding-window minimum of the required gain over [n, n + look] (monotonic deque)
            int[] dq = new int[count + 1];
            int head = 0, tail = 0;
            float[] target = new float[count];
            int next = 0;
            for (int n = 0; n < count; n++)
            {
                int limit = Math.Min(count - 1, n + look);
                while (next <= limit)
                {
                    while (tail > head && req[dq[tail - 1]] >= req[next]) tail--;
                    dq[tail++] = next++;
                }
                while (dq[head] < n) head++;
                target[n] = req[dq[head]];
            }

            float g = 1f;
            float attCoef = 1f - MathF.Exp(-1f / (0.0012f * MixSampleRate));
            float relCoef = 1f - MathF.Exp(-1f / (0.090f * MixSampleRate));
            for (int n = 0; n < count; n++)
            {
                float t = target[n];
                g += (t < g ? attCoef : relCoef) * (t - g);
                float yl = l[n] * g, yr = r[n] * g;
                // Soft knee catches anything the smoothed gain lets through
                l[n] = SoftCeil(yl, ceiling);
                r[n] = SoftCeil(yr, ceiling);
            }
        }

        static float SoftCeil(float x, float ceiling)
        {
            float knee = ceiling * 0.9f;
            float a = MathF.Abs(x);
            if (a <= knee) return x;
            float over = (a - knee) / (ceiling - knee + 1e-6f);
            float y = knee + (ceiling - knee) * MathF.Tanh(over);
            return MathF.Sign(x) * y;
        }

        // Freeverb-style plate: 8 damped combs + 4 allpasses per side, right side offset for width,
        // ~18 ms predelay so transients stay dry and clear before the tail blooms.
        /// <summary>RBJ-cookbook biquad (transposed direct form II). Used for the gentle bus EQ moves.</summary>
        struct Biquad
        {
            float b0, b1, b2, a1, a2, z1, z2;

            static Biquad From(double b0, double b1, double b2, double a0, double a1, double a2) => new()
            {
                b0 = (float)(b0 / a0), b1 = (float)(b1 / a0), b2 = (float)(b2 / a0),
                a1 = (float)(a1 / a0), a2 = (float)(a2 / a0)
            };

            public static Biquad Peaking(double hz, double q, double dB)
            {
                double A = Math.Pow(10, dB / 40), w = 2 * Math.PI * hz / MixSampleRate, al = Math.Sin(w) / (2 * q), c = Math.Cos(w);
                return From(1 + al * A, -2 * c, 1 - al * A, 1 + al / A, -2 * c, 1 - al / A);
            }

            public static Biquad HighShelf(double hz, double dB, double slope = 0.8)
            {
                double A = Math.Pow(10, dB / 40), w = 2 * Math.PI * hz / MixSampleRate, c = Math.Cos(w), s = Math.Sin(w);
                double al = s / 2 * Math.Sqrt((A + 1 / A) * (1 / slope - 1) + 2), sq = 2 * Math.Sqrt(A) * al;
                return From(A * ((A + 1) + (A - 1) * c + sq), -2 * A * ((A - 1) + (A + 1) * c), A * ((A + 1) + (A - 1) * c - sq),
                            (A + 1) - (A - 1) * c + sq, 2 * ((A - 1) - (A + 1) * c), (A + 1) - (A - 1) * c - sq);
            }

            public static Biquad LowPass(double hz, double q = 0.707)
            {
                double w = 2 * Math.PI * Math.Min(hz, MixSampleRate * 0.45) / MixSampleRate, al = Math.Sin(w) / (2 * q), c = Math.Cos(w);
                return From((1 - c) / 2, 1 - c, (1 - c) / 2, 1 + al, -2 * c, 1 - al);
            }

            public float Process(float x)
            {
                float y = b0 * x + z1;
                z1 = b1 * x - a1 * y + z2;
                z2 = b2 * x - a2 * y;
                return y;
            }
        }

        /// <summary>Runs the same EQ curve (one or more biquads in series) over both channels.</summary>
        static void ApplyStereoEq(float[] bufL, float[] bufR, params Biquad[] chain)
        {
            var cl = (Biquad[])chain.Clone();
            var cr = (Biquad[])chain.Clone();
            for (int n = 0; n < bufL.Length; n++)
            {
                float l = bufL[n], r = bufR[n];
                for (int i = 0; i < cl.Length; i++) { l = cl[i].Process(l); r = cr[i].Process(r); }
                bufL[n] = l; bufR[n] = r;
            }
        }

        /// <summary>Low-pass whose cutoff follows a curve (smoothed per sample so section changes glide).</summary>
        static void ApplyTimeVaryingLowPass(float[] bufL, float[] bufR, Func<int, float> cutoffAt, float glideSec)
        {
            var fL = new SvfFilter(); var fR = new SvfFilter();
            float cur = cutoffAt(0);
            float coef = 1f - MathF.Exp(-64f / (Math.Max(0.01f, glideSec) * MixSampleRate));
            for (int n = 0; n < bufL.Length; n++)
            {
                if ((n & 63) == 0)
                {
                    // Glide in log-frequency so opening and closing sound even
                    float target = cutoffAt(n);
                    cur = MathF.Exp(MathF.Log(cur) + coef * (MathF.Log(target) - MathF.Log(cur)));
                    fL.Set(cur, 0.62f); fR.Set(cur, 0.62f);
                }
                bufL[n] = fL.ProcessLow(bufL[n]);
                bufR[n] = fR.ProcessLow(bufR[n]);
            }
        }

        /// <summary>
        /// Shared plate: input diffusion into an 8-line feedback delay network with a Hadamard mixing matrix,
        /// per-line high-frequency damping (so the tail darkens as it decays, like a real room), and slow
        /// delay modulation on two lines so sustained chords don't ring metallically.
        /// </summary>
        static void RenderPlateReverb(float[] inL, float[] inR, float[] outL, float[] outR, float rt60, float damping)
        {
            int[] lens = { 1031, 1327, 1523, 1801, 2053, 2311, 2633, 2917 };
            const int N = 8;
            int predelay = (int)(0.020 * MixSampleRate);
            var lines = new float[N][];
            var gains = new float[N];
            var lp = new float[N];
            int[] w = new int[N];
            for (int i = 0; i < N; i++)
            {
                lines[i] = new float[lens[i] + 16];
                gains[i] = MathF.Pow(10f, -3f * lens[i] / (rt60 * MixSampleRate));
            }
            int[] apLenL = { 142, 107, 379, 277 }, apLenR = { 151, 113, 397, 263 };
            var apL = apLenL.Select(l => new float[l]).ToArray();
            var apR = apLenR.Select(l => new float[l]).ToArray();
            int[] apIL = new int[4], apIR = new int[4];
            float[] y = new float[N];
            float modPh = 0f, modInc = MathF.Tau * 0.37f / MixSampleRate;
            float inv = 1f / MathF.Sqrt(N);
            int len = inL.Length;

            static float Allpass(float x, float[] buf, ref int idx, float g)
            {
                float d = buf[idx];
                float v = x + g * d;
                buf[idx] = v;
                idx = idx + 1 == buf.Length ? 0 : idx + 1;
                return d - g * v;
            }

            for (int n = 0; n < len; n++)
            {
                int src = n - predelay;
                float xl = src >= 0 ? inL[src] : 0f, xr = src >= 0 ? inR[src] : 0f;
                for (int a = 0; a < 4; a++)
                {
                    float g = a < 2 ? 0.70f : 0.60f;
                    xl = Allpass(xl, apL[a], ref apIL[a], g);
                    xr = Allpass(xr, apR[a], ref apIR[a], g);
                }

                modPh += modInc; if (modPh > MathF.Tau) modPh -= MathF.Tau;
                float m0 = 6f + 5f * MathF.Sin(modPh), m4 = 6f + 5f * MathF.Cos(modPh * 0.83f);

                // Read each line (fractional read on the modulated ones), damp, and apply the decay gain
                for (int i = 0; i < N; i++)
                {
                    float[] b = lines[i];
                    float rd = w[i] - lens[i] + (i == 0 ? m0 : i == 4 ? m4 : 0f);
                    while (rd < 0f) rd += b.Length;
                    int i0 = (int)rd; float fr = rd - i0;
                    if (i0 >= b.Length) i0 -= b.Length;   // float rounding can land exactly on the end
                    int i1 = i0 + 1 == b.Length ? 0 : i0 + 1;
                    float d = b[i0] + (b[i1] - b[i0]) * fr;
                    lp[i] = d * (1f - damping) + lp[i] * damping;
                    y[i] = lp[i] * gains[i];
                }

                // In-place fast Walsh-Hadamard transform (energy-preserving with the 1/sqrt(8) scale)
                for (int h = 1; h < N; h <<= 1)
                    for (int i = 0; i < N; i += h << 1)
                        for (int j = i; j < i + h; j++)
                        {
                            float p = y[j], q = y[j + h];
                            y[j] = p + q; y[j + h] = p - q;
                        }

                float oL = 0f, oR = 0f;
                for (int i = 0; i < N; i++)
                {
                    float fb = y[i] * inv + (i < 4 ? xl : xr) * 0.5f;
                    lines[i][w[i]] = fb;
                    w[i] = w[i] + 1 == lines[i].Length ? 0 : w[i] + 1;
                    float tap = lp[i];
                    if ((i & 1) == 0) oL += tap; else oR += tap;
                    if (i == 1 || i == 6) oL -= tap * 0.4f;
                    if (i == 2 || i == 5) oR -= tap * 0.4f;
                }
                outL[n] = oL * 1.6f;
                outR[n] = oR * 1.6f;
            }
        }

        record FillNote(double OffsetBeats, double LenBeats, int Midi, float Vel);
        record TransitionFill(double StartBeat, FillNote[] BassNotes);

        static ChordStep? PassingChordForDegree(int deg, bool rich) => deg switch
        {
            0  => rich ? ChordLib["Imaj7"] : ChordLib["I"],
            2  => rich ? ChordLib["ii7"]   : ChordLib["ii"],
            4  => rich ? ChordLib["iii7"]  : ChordLib["iii"],
            5  => rich ? ChordLib["IVmaj7"]: ChordLib["IV"],
            7  => ChordLib["V"],
            9  => rich ? ChordLib["vi7"]   : ChordLib["vi"],
            11 => ChordLib["V"], // V/7 inversion (e.g. G/B between C and Am) instead of a crunchy viidim
            _  => null
        };

        // Each group spans one beat. R = root, F = chord fifth, O = octave,
        // - extends a note and . leaves a gap. Chord attacks (X) answer the bass.
        record BassPhrase(string Bass, string Chords);
        static readonly BassPhrase[] HousePhrases =
        {
            new("R--." + "..R-" + ".R-." + "..F.", "...." + "X..." + "...." + "X..."),
            new("..R-" + ".R-." + "..R-" + ".O..", "X..." + "...." + "X..." + "...X"),
            new("R-.R" + "-.F." + "R--." + ".R-.", "...." + ".X.." + "...." + "X..."),
            new("..R-" + "--.R" + "-.O." + "..R-", "X..." + "...." + "...." + "X..."),
            new("R---" + "-.R." + "..R-" + ".F.O", "...." + "...." + "X..." + "X..."),
            new("R-.R" + "-.R-" + "..F." + "R-..", "...." + "...." + "X..." + "..X."),
        };
        static readonly BassPhrase[] OpenPhrases =
        {
            new("R---" + "---." + "..R-" + "--..", "...." + "...." + "X..." + "...."),
            new("R---" + "-..." + "R---" + "-.F.", "...." + "..X." + "...." + "...."),
            new("R---" + "----" + "---." + ".O..", "...." + "...." + "...." + "X..."),
            new("R---" + "..R-" + "---." + "..R.", "...." + "X..." + "...." + "X..."),
        };

        // S snare, C clap, T tom, H high conga, L low conga, R rim.
        // Builds reserve the final eighth for the drop. Half builds use the last two beats.
        static readonly string[] BuildPatterns =
        {
            "S..." + "C.S." + "S..H" + "T...",
            "R..R" + "C..." + "H.L." + "CT..",
            "S.S." + "C..R" + "S.SS" + "C...",
            "T..." + "R.T." + "C..R" + "HT..",
            "C..." + "S..S" + "T.H." + "LS..",
            "R.H." + "L.R." + "H..L" + "T...",
        };
        static readonly string[] TurnPatterns = { "S.HT", "C.R.", "T.HL", "S..C", "R.LT", "C..." };

        static TransitionFill? PlanTransitionFill(
            int curRoot, ChordStep curCh, ChordStep nextCh, double lenBeats,
            int bar, int energy, bool suppress, Random rng)
        {
            // Harmony changes live in the shared progression, never in an audio-only overlay.
            if (suppress || lenBeats < 3.99 || bar % 2 == 0) return null;
            if (rng.NextDouble() > (energy >= 3 ? 0.72 : 0.45)) return null;
            int fifth = curCh.Intervals.Contains(7) ? 7 : 12;
            int delta = (nextCh.SemitoneOffset - curCh.SemitoneOffset + 18) % 12 - 6;
            int approach = 0;
            // Only step into the next root through a diatonic note on the weak eighth.
            if (!curCh.Adventurous && !nextCh.Adventurous && Math.Abs(delta) >= 3)
            {
                for (int distance = 1; distance <= 2; distance++)
                {
                    int candidate = delta - Math.Sign(delta) * distance;
                    int degree = (curCh.SemitoneOffset + candidate + 12) % 12;
                    if (degree is 0 or 2 or 4 or 5 or 7 or 9 or 11)
                    {
                        approach = candidate;
                        break;
                    }
                }
            }
            FillNote Hit(double beforeEnd, double length, int interval, float strength) =>
                new FillNote(lenBeats - beforeEnd, length, curRoot + interval, strength);
            int choice = rng.Next(energy >= 3 ? 4 : 2);
            FillNote[] notes = choice switch
            {
                0 => new[] { Hit(0.5, 0.44, approach != 0 ? approach : fifth, 0.87f) },
                1 => new[] { Hit(1, 0.44, 0, 0.95f), Hit(0.5, 0.40, approach != 0 ? approach : 12, 0.84f) },
                2 => new[] { Hit(1, 0.44, 12, 0.90f), Hit(0.5, 0.20, fifth, 0.80f), Hit(0.25, 0.18, 0, 0.86f) },
                _ => new[] { Hit(0.75, 0.20, 0, 0.88f), Hit(0.5, 0.38, fifth, 0.92f) },
            };
            return new TransitionFill(notes[0].OffsetBeats, notes);
        }

        // =====================================================================
        //  Offline Stereo Track Baker -> Reusable WAV File -> Raylib Music
        // =====================================================================
        static string? BakePracticeBackingTrack(DrillArrangement arr, int bars, float leadInSec, string fileName = PracticeBackingFile)
        {
            var rng = new Random(arr.Seed);
            bars = Math.Max(1, bars);
            double spb = 60.0 / arr.Bpm;
            double barSec = spb * 4.0;
            double musicSec = bars * barSec;
            bool loopMode = leadInSec <= 0.05f;      // DEV audition loops have no lead-in
            if (loopMode) leadInSec = 0f;
            const double tailSec = 2.5;               // reverb/delay tail; loops fold it back onto the start
            double totalSec = leadInSec + musicSec + tailSec;

            EnsureCustomSoundBanksLoaded();
            WavetableBank activeWt = wavetableBanks[rng.Next(wavetableBanks.Count)];
            MultiSampleBank? activeMs = multiSampleBanks.Count > 0 ? multiSampleBanks[rng.Next(multiSampleBanks.Count)] : null;
            bool edm = IsElectronicPalette(arr.Palette);

            int totalSamples = Math.Max(1, (int)(totalSec * MixSampleRate));
            int leadSamples = (int)(leadInSec * MixSampleRate);
            int loopSamples = Math.Max(1, (int)(musicSec * MixSampleRate));
            float[] drumL = new float[totalSamples], drumR = new float[totalSamples];
            float[] snareVerbL = new float[totalSamples], snareVerbR = new float[totalSamples];
            bool hasClapThrow = arr.Groove.ClapThrowDelay > 0.01f;
            float[]? drumDelayL = hasClapThrow ? new float[totalSamples] : null;
            float[]? drumDelayR = hasClapThrow ? new float[totalSamples] : null;
            float[] bassL = new float[totalSamples], bassR = new float[totalSamples];
            float[] padL  = new float[totalSamples], padR  = new float[totalSamples];
            float[] arpL  = new float[totalSamples], arpR  = new float[totalSamples];
            float[] fxL   = new float[totalSamples], fxR   = new float[totalSamples];
            float[] bassGate = new float[totalSamples];
            Array.Fill(bassGate, 1f);

            var g = arr.Groove;
            string gStyle = GrooveStyleId(g);
            int tonicPcKit = ((arr.KeySig * 7) % 12 + 12) % 12;
            var kit = KitFor(g);
            float kickHz = TunedKickHz(tonicPcKit);
            var kickRR    = new RoundRobin(DrumVariants("Kick", g, kit, kickHz, rng), rng);
            var snareRR   = new RoundRobin(DrumVariants("Snare", g, kit, kickHz, rng), rng);
            var hatCRR    = new RoundRobin(DrumVariants("HatClosed", g, kit, kickHz, rng), rng);
            var hatORR    = new RoundRobin(DrumVariants("HatOpen", g, kit, kickHz, rng), rng);
            var rimRR     = new RoundRobin(DrumVariants("Rim", g, kit, kickHz, rng), rng);
            var clapRR    = new RoundRobin(DrumVariants("Clap", g, kit, kickHz, rng), rng);
            var crashRR   = new RoundRobin(DrumVariants("Crash", g, kit, kickHz, rng), rng);
            var shakerRR  = new RoundRobin(DrumVariants("Shaker", g, kit, kickHz, rng), rng);
            var congaHiTakes = DrumVariants("CongaHi", g, kit, kickHz, rng);
            var congaLoTakes = DrumVariants("CongaLo", g, kit, kickHz, rng);
            var tomTakes     = DrumVariants("Tom", g, kit, kickHz, rng);

            var rideUser = PickUserDrumTakes("Ride", g, kit, rng);
            bool congaHiUser = FilterDrumPool("CongaHi", g, kit).Count > 0, congaLoUser = FilterDrumPool("CongaLo", g, kit).Count > 0;
            bool tomUser = FilterDrumPool("Tom", g, kit).Count > 0;
            // Layer decisions (ride, extra pads, lead) use their own stream so they never reshuffle the core groove
            var layerRng = new Random(arr.Seed ^ 0x2A1D3);
#if DEV_TOOLS
            string? DevArg(string flag)
            {
                var a = Environment.GetCommandLineArgs(); int i = Array.IndexOf(a, flag);
                return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
            }
#endif

            // --- Ride: its own element, normally once per beat on top of the hats ---
            float[][] rideTakes = rideUser ?? RideVariants(kit.HatBright).Take(3).ToArray();
            float[] rideBellTake = rideUser != null ? rideUser[0] : RideVariants(kit.HatBright)[3];
            var rideHumanRng = new Random(arr.Seed ^ 0x51DF);
            var rideRR = new RoundRobin(rideTakes, new Random(arr.Seed ^ 0x51DE)); // own stream: toggling the ride never reshuffles the groove
            bool jazzyGroove = gStyle is "neo_soul" or "bossa_nova" or "funk_pocket" or "boom_bap" or "chill_lofi" or "adv_halftime";
            double rideChance = jazzyGroove ? 0.60
                : gStyle is "afrobeats" or "afro_swing" or "amapiano" or "pop_backbeat" or "bedroom_pop" ? 0.40
                : gStyle is "hardstyle" or "hard_4floor" ? 0.15
                : gStyle == "ambient_cinematic" ? 0.25 : 0.35;
            bool rideOn = layerRng.NextDouble() < rideChance;
#if DEV_TOOLS
            if (DevArg("--ride") is string rideArg) rideOn = rideArg != "off";
#endif
            // 0 = quarters, 1 = offbeat 8ths (house/garage lift), 2 = jazz "spang-a-lang", 3 = quarters with a bell on bar downbeats
            int ridePattern = 0;
            if (layerRng.NextDouble() < 0.28)
                ridePattern = jazzyGroove ? 2
                    : gStyle is "edm_4otfloor" or "bass_house" or "prog_house" or "ukg_2step" or "chill_ukg" or "dnb_liquid" ? 1 : 3;
            else if (layerRng.NextDouble() < 0.06) ridePattern = layerRng.Next(1, 4); // the odd wildcard
            // 0 = whole track, 1 = drop / energy-3 bars only, 2 = second half of every 4-bar phrase
            double rsec = layerRng.NextDouble();
            int rideSection = jazzyGroove ? (rsec < 0.6 ? 0 : rsec < 0.85 ? 1 : 2) : (rsec < 0.25 ? 0 : rsec < 0.80 ? 1 : 2);
            float[] kick = kickRR.Next(), crash = crashRR.Next();

            bool houseFamily = gStyle is "edm_4otfloor" or "bass_house" or "prog_house" or "hard_4floor" or "hardstyle";
            bool halftimeFamily = gStyle is "riddim_liquid" or "liquid_half" or "adv_halftime";
            bool fourFloor = houseFamily || gStyle == "dembow";
            bool clapReplacesSnare = g.ClapBackbeat || (edm && gStyle is "edm_4otfloor" or "dembow" or "liquid_half" && rng.NextDouble() < 0.5);
            bool clapLayersSnare   = !clapReplacesSnare && gStyle is not ("chill_lofi" or "afro_swing" or "boom_bap" or "bossa_nova"
                                        or "ambient_cinematic" or "deep_dubstep" or "funk_pocket" or "chill_ukg" or "neo_soul") && rng.NextDouble() < 0.7;

            // Brush kit for the softer acoustic grooves: brush slaps replace the snare (and claps), a continuous
            // sweep fills the space between backbeats, and the kick and hats are played more lightly.
            bool brushKit = !edm && (gStyle is "chill_lofi" or "pop_backbeat" or "adv_halftime" && rng.NextDouble() < 0.6
                                     || gStyle is "neo_soul" or "bedroom_pop" && rng.NextDouble() < 0.4
                                     || gStyle is "bossa_nova" or "ambient_cinematic");
            float[]? brushSweep = null;
            if (brushKit)
            {
                var brushRng = new Random(arr.Seed ^ 0xB2A5);
                snareRR = new RoundRobin(new[] { SynthBrushSlap(1f, brushRng), SynthBrushSlap(0.94f, brushRng), SynthBrushSlap(1.06f, brushRng), SynthBrushSlap(0.98f, brushRng) }, rng);
                brushSweep = SynthBrushSweep((float)(spb * 2.0), brushRng);
                clapReplacesSnare = false;
                clapLayersSnare = false;
            }

            // ---------------- Groove feel (micro-timing + dynamics per genre) ----------------
            // Offsets in ms: positive = laid back. Accent = hat velocity by 16th position within the beat.
            float snareLateMs = gStyle switch
            {
                "neo_soul" => 12f, "boom_bap" => 9f, "ambient_cinematic" => 6f, "deep_dubstep" => 5f,
                "bedroom_pop" => 4f, "chill_ukg" => 3f, "afrobeats" => 2f, "bossa_nova" or "funk_pocket" => 0.5f,
                "chill_lofi" => 7f, "riddim_liquid" or "liquid_half" or "adv_halftime" => 4f,
                "ukg_2step" => 3f, "dnb_liquid" or "adv_break" => 2f, _ => houseFamily ? 1.5f : 2.5f
            };
            float offHatMs = houseFamily ? -1.5f : gStyle is "neo_soul" ? 5f : gStyle is "boom_bap" ? 4f
                           : gStyle is "ukg_2step" or "chill_lofi" or "chill_ukg" ? 3f : gStyle == "funk_pocket" ? 0f : 1f;   // house pushes, garage drags
            float[] hatAccent = houseFamily ? new[] { 0.72f, 0.50f, 1.00f, 0.56f }
                              : gStyle is "dnb_liquid" ? new[] { 1.00f, 0.48f, 0.80f, 0.62f }
                              : gStyle is "funk_pocket" ? new[] { 1.00f, 0.42f, 0.86f, 0.50f }
                              : gStyle is "boom_bap" or "neo_soul" ? new[] { 0.90f, 0.40f, 0.62f, 0.44f }
                              : new[] { 1.00f, 0.52f, 0.78f, 0.58f };
            float driftMaxMs = gStyle is "chill_lofi" or "neo_soul" or "boom_bap" ? 4.5f : houseFamily ? 1.6f : gStyle == "funk_pocket" ? 1.8f : 2.8f;
            bool shakerTop = gStyle is "bass_house" or "prog_house" or "edm_4otfloor" or "afro_swing" or "amapiano" or "dembow" or "ukg_2step"
                                    or "afrobeats" or "bossa_nova" or "chill_ukg";
            bool congas    = gStyle is "afro_swing" or "amapiano" or "dembow" or "bass_house" or "afrobeats" or "bossa_nova";
            bool ghostSnares = gStyle is "dnb_liquid" or "adv_break" or "ukg_2step" or "liquid_half" or "funk_pocket" or "neo_soul" or "chill_ukg";
            bool hatRolls   = halftimeFamily || gStyle is "dnb_liquid" or "ukg_2step" or "deep_dubstep";
            // Overall drum weight per genre: ambient and bossa sit far back, hardstyle kicks lead the mix
            float kitGain = gStyle switch { "ambient_cinematic" => 0.55f, "bossa_nova" => 0.80f, "bedroom_pop" => 0.90f, _ => 1f };
            int Ms(float ms) => (int)(ms * 0.001f * MixSampleRate);
            float drift = 0f;
            float NextDrift()
            {
                drift = drift * 0.82f + SampleStandardNormal(rng) * 0.55f;
                drift = Math.Clamp(drift, -driftMaxMs, driftMaxMs);
                return drift;
            }
            float Vary(float amt) => 1f + ((float)rng.NextDouble() * 2f - 1f) * amt;

            // Wide clap: two different takes, the right one ~9 ms late (Haas) for width without phasing in mono
            void StampClap(float[] l, float[] r, int idx, float v)
            {
                if (brushKit) { StampMonoSample(l, r, snareRR.Next(), idx, v * 0.80f, 0.05f); return; }
                StampMonoSample(l, r, clapRR.Next(), idx, v * 0.78f, -0.32f);
                StampMonoSample(l, r, clapRR.Next(), idx + Ms(9f), v * 0.62f, 0.32f);
            }

            int BeatToSample(double beatFromBar1) => leadSamples + (int)(beatFromBar1 * spb * MixSampleRate);
            int barSamples = (int)(barSec * MixSampleRate);

            // ---------------- Song structure ----------------
            // Energy 2 = groove (lighter hats, no arp), 3 = drop (full hats, clap layer, arp, octave bass).
            // Default 8-bar drills: groove for 4 bars, a half-bar build, then the drop.
            // Song-form devices planned by PlanSongForm (ignored for audition loops)
            int introBars = loopMode ? 0 : Math.Clamp(arr.IntroBars, 0, Math.Max(0, bars - 2));
            int brkStart = !loopMode && arr.BreakStart > 0 && arr.BreakStart + arr.BreakLen <= bars ? arr.BreakStart : -1;
            int brkLen = brkStart >= 0 ? arr.BreakLen : 0;
            bool InIntro(int b) => b >= 0 && b < introBars;
            bool InBreak(int b) => brkStart >= 0 && b >= brkStart && b < brkStart + brkLen;
            // The bar whose fill brings the drums back in
            bool EntryBar(int b) => (introBars > 0 && b == introBars - 1) || (brkStart >= 0 && b == brkStart + brkLen - 1);
            // Whole kit silent here (the entry bar keeps its fill: club styles roll the whole bar, bands fill the back half)
            bool DrumsOut(int b, int step) => (InIntro(b) || (InBreak(b) && !arr.BreakKickOnly)) && !(EntryBar(b) && (edm || step >= 8));
            bool KickOut(int b) => InBreak(b) && arr.BreakKickOnly;

            // Bass follows the form: club intros hold it back until the drop; band intros bring it in halfway;
            // a club kick-drop takes the bass with it. Short ramps keep the gate click-free.
            void GateBass(int fromBar, int toBar)
            {
                int a0 = BeatToSample(fromBar * 4.0), b0 = BeatToSample(toBar * 4.0);
                const int ramp = 220;
                for (int n = Math.Max(0, a0 - ramp); n < Math.Min(totalSamples, b0); n++)
                {
                    float gv = n < a0 ? (a0 - n) / (float)ramp : n >= b0 - ramp ? 1f - (b0 - n) / (float)ramp : 0f;
                    bassGate[n] = Math.Min(bassGate[n], Math.Clamp(gv, 0f, 1f));
                }
            }
            if (introBars > 0) GateBass(0, edm || introBars <= 2 ? introBars : introBars / 2);
            if (brkStart >= 0 && arr.BreakKickOnly && edm) GateBass(brkStart, brkStart + brkLen);

            int Energy(int bar)
            {
                if (InIntro(bar) || InBreak(bar)) return 1;
                if (bars <= 4) return 3;
                bar = ((bar % bars) + bars) % bars;
                return (bar % 8 < 4 && (bar / 8) % 2 == 0) ? 2 : 3;
            }
            bool FullBuild(int bar) => (bar % 8 == 7 && (bar < bars - 1 || loopMode)) || EntryBar(bar);
            bool HalfBuild(int bar) =>
                !FullBuild(bar) && ((bar % 8 == 3 && bar < bars - 1 && Energy(bar + 1) > Energy(bar))
                                 || (loopMode && bar == bars - 1 && bars < 8));
            bool SectionStart(int bar) => bar % 8 == 0 && (bar > 0 || leadInSec > 0.05f || loopMode);

            // Bar-to-bar phrasing: a gentle 4-bar arch (rise into bar 3, ease off on the turnaround) on top of
            // an 8-bar arc, so repeated bars are never played at exactly the same intensity.
            float PhraseVel(int bar)
            {
                int b = ((bar % Math.Max(1, bars)) + bars) % Math.Max(1, bars);
                float arch = (b % 4) switch { 0 => 0.95f, 1 => 0.98f, 2 => 1.02f, _ => 0.97f };
                float arc = b % 8 < 4 ? 0.98f : 1.02f;
                return arch * arc;
            }

            // 1. Count-in + lead-in riser so bar 1 lands like a drop
            if (!loopMode)
            {
                for (int b = -4; b < 0; b++)
                    StampMonoSample(drumL, drumR, rimRR.Next(), BeatToSample(b), b == -4 ? 0.62f : 0.42f, 0f);
                if (edm)
                {
                    int riseLen = Math.Min(leadSamples, barSamples);
                    RenderRiser(fxL, fxR, leadSamples - riseLen, riseLen, 0.20f, rng);
                    RenderReverseCrash(fxL, fxR, crashRR.Next(), leadSamples, (int)Math.Min(leadSamples, spb * 2 * MixSampleRate), 0.30f);
                }
            }

            int drumVar = rng.Next(3); // 0 = standard groove, 1 = extra kick syncopation, 2 = alternate hat/ghost feel
            int bassBase = rng.Next(4); // 4 distinct rhythmic pockets per bass family
            int compBase = rng.Next(4); // 4 distinct comping rhythms (including delayed / off-beat-1 entries)
            int arpBase = rng.Next(6); // 6 syncopated 16th-note arp gate masks
            int arpDir  = rng.Next(4); // 0 = up-down, 1 = up, 2 = down, 3 = broken 1-3-2-4

            // Keep a recognisable A/B/A/turnaround shape. Choose before parallel rendering.
            var phraseRng = new Random(arr.Seed ^ 0x514D);
            int bassAnswer = (bassBase + 1 + phraseRng.Next(3)) % 4;
            int compAnswer = (compBase + 1 + phraseRng.Next(3)) % 4;
            int buildBase = gStyle is "afro_swing" or "amapiano" ? 5 : phraseRng.Next(5);
            int turnBase = phraseRng.Next(TurnPatterns.Length);
            bool DrumTurn(int b) => b % 4 == 3 && !FullBuild(b) && !HalfBuild(b);
            bool DrumLead(int b) => FullBuild(b) || HalfBuild(b) || DrumTurn(b);

            // 2. Drums: groove, builds, turnarounds and drop gaps
            var hatEvents = new List<(int idx, bool isOpen, float gain, float pan)>();
            var kickHits = new List<int>();

            // --- Pitched hand percussion: congas and toms follow the chord under them ---
            int keyFifthPc = (tonicPcKit + 7) % 12;
            int[] ChordPcsAt(int bar, double beat)
            {
                var c = arr.ChordAt(bar, beat);
                return c.Intervals.Select(iv => ((tonicPcKit + c.SemitoneOffset + iv) % 12 + 12) % 12).Distinct().ToArray();
            }
            int CongaLoMidi(int bar, double beat)
            {
                var pcs = ChordPcsAt(bar, beat);
                var c = arr.ChordAt(bar, beat);
                int rootPc = ((tonicPcKit + c.SemitoneOffset) % 12 + 12) % 12;
                int best = 57; double bestScore = double.MaxValue;
                for (int m = 52; m <= 61; m++)
                {
                    int pc = m % 12; if (Array.IndexOf(pcs, pc) < 0) continue;
                    // Stay near A3, prefer the key's tonic/5th (so the drum "sits" in the key) and the chord root
                    double sc = Math.Abs(m - 57) - (pc == tonicPcKit || pc == keyFifthPc ? 2.0 : 0) - (pc == rootPc ? 1.5 : 0);
                    if (sc < bestScore) { bestScore = sc; best = m; }
                }
                return best;
            }
            int CongaHiMidi(int bar, double beat)
            {
                int lo = CongaLoMidi(bar, beat); var pcs = ChordPcsAt(bar, beat);
                int best = lo + 7; double bestScore = double.MaxValue;
                for (int m = lo + 3; m <= lo + 9; m++)
                {
                    if (Array.IndexOf(pcs, m % 12) < 0) continue;
                    double sc = Math.Abs(m - (lo + 7));
                    if (sc < bestScore) { bestScore = sc; best = m; }
                }
                return best;
            }
            var tunedRR = new Dictionary<(char, int), RoundRobin>();
            float[] TunedTake(char kind, int midi)
            {
                if (!tunedRR.TryGetValue((kind, midi), out var rr))
                {
                    var takes = kind switch
                    {
                        'H' => TunedPercTakes("CongaHi", midi, congaHiUser ? congaHiTakes : null),
                        'L' => TunedPercTakes("CongaLo", midi, congaLoUser ? congaLoTakes : null),
                        _   => TunedPercTakes("Tom", midi, tomUser ? tomTakes : null),
                    };
                    tunedRR[(kind, midi)] = rr = new RoundRobin(takes, rng);
                }
                return rr.Next();
            }
            float[] TunedHit(char kind, int bar, int step) =>
                TunedTake(kind, kind == 'H' ? CongaHiMidi(bar, step * 0.25) : CongaLoMidi(bar, step * 0.25));
            // Toms walk down through the chord tones (G2-G3 region) during a fill, like a drummer going round the kit
            float[] TomHit(int bar, int step, int nth)
            {
                var pcs = ChordPcsAt(bar, step * 0.25);
                var tones = Enumerable.Range(43, 13).Where(m => Array.IndexOf(pcs, m % 12) >= 0).OrderByDescending(m => m).ToList();
                int midi = tones.Count == 0 ? 50 : tones[Math.Min(nth, tones.Count - 1)];
                return TunedTake('T', midi);
            }

            for (int bar = 0; bar < bars; bar++)
            {
                int energy = Energy(bar);
                bool full = FullBuild(bar), half = HalfBuild(bar);
                bool fillBar = DrumTurn(bar);
                string drumPattern = full || half
                    ? BuildPatterns[(buildBase + bar / 4) % BuildPatterns.Length]
                    : TurnPatterns[(turnBase + bar / 4) % TurnPatterns.Length];
                bool rollThisBar = hatRolls && energy >= 3 && !DrumLead(bar)
                    && bar % 4 == 1 && rng.NextDouble() < 0.35;
                bool rideThisBar = rideOn && !DrumLead(bar) && (rideSection == 0 || (rideSection == 1 ? energy >= 3 : bar % 4 >= 2));
                float hatThin = rideThisBar ? 0.85f : 1f;   // hats step back a touch while the ride speaks
                int tomStep = 0;
                // Slow "hand on the fader" swell across two bars so hats breathe instead of repeating identically
                float barSwell = (1f + 0.07f * MathF.Sin(MathF.PI * (bar % 2) + 0.4f)) * PhraseVel(bar);

                if ((SectionStart(bar) || (bar % 8 == 4 && Energy(bar) > Energy(bar - 1)) || (bar > 0 && EntryBar(bar - 1)))
                    && !DrumsOut(bar, 0))
                {
                    int idx0 = BeatToSample(bar * 4.0);
                    var cr = crashRR.Next();
                    StampMonoSample(drumL, drumR, cr, idx0, edm ? 0.40f : 0.28f, 0.25f);
                    StampMonoSample(snareVerbL, snareVerbR, cr, idx0, 0.20f, 0.2f);
                    if (edm && SectionStart(bar)) RenderImpact(fxL, fxR, idx0, 0.34f, rng);
                }

                if (edm && (full || half))
                {
                    double riseBeats = full ? 4.0 : 2.0;
                    int rs = BeatToSample(bar * 4.0 + 4.0 - riseBeats);
                    RenderRiser(fxL, fxR, rs, BeatToSample(bar * 4.0 + 4.0) - rs, full ? 0.26f : 0.18f, rng);
                    RenderReverseCrash(fxL, fxR, crashRR.Next(), BeatToSample(bar * 4.0 + 4.0), (int)(spb * (full ? 2.0 : 1.0) * MixSampleRate), full ? 0.34f : 0.24f);
                }

                // Drop gap: the last half-beat before a drop goes silent under the riser (EDM only; acoustic
                // and chill tracks keep the bass flowing into the next section instead)
                if (edm && (full || half))
                {
                    int gapStart = BeatToSample(bar * 4.0 + 3.5), gapEnd = BeatToSample(bar * 4.0 + 4.0);
                    const int fade = 220;
                    for (int n = Math.Max(0, gapStart - fade); n < Math.Min(totalSamples, gapEnd); n++)
                        bassGate[n] = Math.Min(bassGate[n], n < gapStart ? (gapStart - n) / (float)fade : 0f);
                }

                bool kickOutBar = KickOut(bar);
                bool halfBackbeat = Array.IndexOf(g.Snare16, 8) >= 0 && Array.IndexOf(g.Snare16, 4) < 0 && Array.IndexOf(g.Snare16, 12) < 0;
                // Two-bar grooves: every second bar plays the B half of the pattern
                bool barB = bar % 2 == 1;
                int[] kick16 = barB && g.Kick16B != null ? g.Kick16B : g.Kick16;
                int[] snare16 = barB && g.Snare16B != null ? g.Snare16B : g.Snare16;

                // Drum-less start: the very first downbeat still lands with a crash and a soft kick
                if (bar == 0 && DrumsOut(0, 0) && !loopMode)
                {
                    int i0 = BeatToSample(0.0);
                    var cr0 = crashRR.Next();
                    StampMonoSample(drumL, drumR, cr0, i0, edm ? 0.36f : 0.26f, 0.25f);
                    StampMonoSample(snareVerbL, snareVerbR, cr0, i0, 0.18f, 0.2f);
                    StampMonoSample(drumL, drumR, kickRR.Next(), i0, 0.80f * kitGain, 0f);
                    kickHits.Add(i0);
                }

                for (int step = 0; step < 16; step++)
                {
                    double beatPos = bar * 4.0 + step * 0.25;
                    if (step % 2 == 1) beatPos += g.Swing * 0.125;
                    int idx = BeatToSample(beatPos);
                    if (DrumsOut(bar, step))
                    {
                        // Drum-less intro / breakdown: a light time-keeper so the pulse is never lost. A soft
                        // clap (rim for band styles) on the backbeat and a quiet closed hat on the off-beat 8ths.
                        if (step is 4 or 12 ? !halfBackbeat : step == 8 && halfBackbeat)
                        {
                            float tv = 0.30f * PhraseVel(bar) * Vary(0.05f);
                            if (edm || clapReplacesSnare) StampClap(drumL, drumR, idx, tv * 0.85f);
                            else StampMonoSample(drumL, drumR, rimRR.Next(), idx, tv * kitGain, 0.12f);
                            StampMonoSample(snareVerbL, snareVerbR, clapRR.Next(), idx, tv * 0.35f, 0f);
                        }
                        if (step % 4 == 2)
                            hatEvents.Add((idx + Ms(NextDrift() + offHatMs), false, 0.13f * Vary(0.10f) * kitGain, -0.18f));
                        continue;
                    }
                    // Non-EDM builds are shorter, quieter fills with no silent gap before the downbeat
                    bool rollZone = edm ? (full ? step < 14 : half && step is >= 8 and < 14)
                                        : (full ? step is >= 8 and < 14 : half && step is >= 10 and < 14);
                    bool gap = edm && (full || half) && step >= 14;
                    bool inFill = fillBar && step >= 12;

                    // --- Kick: the anchor stays on the grid; velocity follows the bar position ---
                    if (!gap && !kickOutBar && Array.IndexOf(kick16, step) >= 0)
                    {
                        float v = (step == 0 ? 0.94f : step == 8 ? 0.88f : 0.82f) * Vary(0.03f) * (brushKit ? 0.86f : 1f) * kitGain;
                        StampMonoSample(drumL, drumR, kickRR.Next(), idx, v, 0f);
                        kickHits.Add(idx);
                    }
                    
                    // Occasional skip kick before the next bar in breaks / garage
                    if (!gap && !inFill && !kickOutBar && !fourFloor && energy >= 3 && step == 15 && bar < bars - 1 && rng.NextDouble() < 0.18)
                    {
                        StampMonoSample(drumL, drumR, kickRR.Next(), idx, 0.55f, 0f);
                        kickHits.Add(idx);
                    }

                    if (!gap && !inFill && !kickOutBar && !fourFloor && drumVar == 1 && bar % 2 == 1 && step == 14
                        && Array.IndexOf(kick16, 14) < 0 && Array.IndexOf(snare16, 14) < 0)
                    {
                        StampMonoSample(drumL, drumR, kickRR.Next(), idx, 0.72f, 0f);
                        kickHits.Add(idx);
                    }
                    if (!gap && !inFill && !kickOutBar && fourFloor && drumVar == 1 && energy >= 3 && bar % 2 == 1 && step == 15
                        && rng.NextDouble() < 0.45)
                    {
                        StampMonoSample(drumL, drumR, kickRR.Next(), idx, 0.56f, 0f);
                        kickHits.Add(idx);
                    }

                    int snareIdx = idx + Ms(snareLateMs + (float)SampleStandardNormal(rng) * 0.5f);

                    // Replace the normal backbeat here so accents never stack with a fill.
                    if (rollZone || inFill)
                    {
                        char hit = drumPattern[inFill ? step - 12 : step];
                        if (hit != '.')
                        {
                            float v = (step % 4 == 0 ? 0.72f : step % 2 == 0 ? 0.51f : 0.39f) * Vary(0.04f) * (edm ? 1f : 0.72f);
                            if (hit == 'C') StampClap(drumL, drumR, idx, v);
                            else
                            {
                                var source = hit switch
                                {
                                    'H' => TunedHit('H', bar, step), 'L' => TunedHit('L', bar, step),
                                    'R' => rimRR.Next(), 'T' => TomHit(bar, step, tomStep++), _ => snareRR.Next(),
                                };
                                float pan = hit == 'H' ? -0.32f : hit is 'L' or 'T' ? 0.26f : 0f;
                                StampMonoSample(drumL, drumR, source, idx, v, pan);
                                StampMonoSample(snareVerbL, snareVerbR, source, idx, v * 0.24f, pan);
                            }
                        }
                    }
                    // --- Backbeat ---
                    else if (!gap && Array.IndexOf(snare16, step) >= 0)
                    {
                        bool backbeat = step is 4 or 12 || (step == 8 && snare16.Length == 1);
                        bool ghost = !backbeat && gStyle is "adv_synco" or "adv_break";
                        float v = (ghost ? 0.26f : step == 12 ? 0.80f : 0.75f) * Vary(0.05f) * PhraseVel(bar);
                        int sIdx = ghost ? idx + Ms(NextDrift()) : snareIdx;

                        if (gStyle is "afro_swing" or "amapiano" or "bossa_nova" or "chill_ukg")
                        {
                            var rm = rimRR.Next();
                            StampMonoSample(drumL, drumR, rm, sIdx, v * 0.80f * kitGain, 0.15f);
                            StampMonoSample(snareVerbL, snareVerbR, rm, sIdx, v * 0.28f, 0.15f);
                        }
                        else if (!ghost && clapReplacesSnare)
                        {
                            bool doThrow = hasClapThrow && ((bar + 1) % Math.Max(1, g.ThrowEveryBars) == 0)
                                            && (step == snare16[^1]); // Last backbeat in the bar
                            float verbAmt = v * (doThrow ? 0.75f : 0.45f) * g.SnareVerbMult;

                            StampClap(drumL, drumR, sIdx, v * 0.95f);
                            StampMonoSample(snareVerbL, snareVerbR, clapRR.Next(), sIdx, verbAmt, 0f);
                            // Big-room / halftime claps get a quiet snare underneath for body
                            if (houseFamily && gStyle != "bass_house" || halftimeFamily)
                                StampMonoSample(drumL, drumR, snareRR.Next(), sIdx, v * 0.32f, 0f);

                            if (doThrow && drumDelayL != null && drumDelayR != null)
                                StampMonoSample(drumDelayL, drumDelayR, clapRR.Next(), sIdx, v * 0.85f, -0.25f);
                        }
                        else
                        {
                            var sn = snareRR.Next();
                            v *= kitGain;
                            StampMonoSample(drumL, drumR, sn, sIdx, v, ghost ? -0.15f : 0.03f);
                            if (!ghost) StampMonoSample(snareVerbL, snareVerbR, sn, sIdx, v * 0.42f, 0f);
                            if (!ghost && clapLayersSnare && energy >= 3)
                                StampClap(drumL, drumR, sIdx + Ms(3f + (float)rng.NextDouble() * 2f), v * 0.55f);
                        }
                    }
                    // --- Ghost notes between backbeats (DnB, garage, liquid) ---
                    else if (!gap && ghostSnares && energy >= 2 && step is 7 or 9 or 15 or 3 && Array.IndexOf(kick16, step) < 0
                             && rng.NextDouble() < (energy >= 3 ? 0.32 : 0.18))
                    {
                        var src = gStyle is "ukg_2step" or "chill_ukg" ? rimRR.Next() : snareRR.Next();
                        StampMonoSample(drumL, drumR, src, idx + Ms(NextDrift()), 0.12f + (float)rng.NextDouble() * 0.08f, -0.2f);
                    }

                    // Thin out the tops behind fills while keeping the kick on its grid.
                    if (gap || inFill || (rollZone && step >= 8)) continue;
                    bool hatStep = Array.IndexOf(g.Hat16, step) >= 0;
                    bool openStep = Array.IndexOf(g.OpenHat16, step) >= 0;
                    if (drumVar == 2 && !openStep && energy >= 3 && step % 4 == 3 && !hatStep && rng.NextDouble() < 0.55)
                        hatStep = true; // Adds subtle 16th-note hat skip
                    bool offEighth = step % 4 == 2;
                    int hIdx = idx + Ms(NextDrift() + (offEighth ? offHatMs : 0f));
                    float accent = hatAccent[step % 4] * barSwell;
                    float hatPan = -0.22f + 0.10f * (step % 4) / 3f;

                    if (rollThisBar && step >= 12) continue;            // the roll below replaces beat 4

                    // --- Ride: separate voice on top of the hats ---
                    if (rideThisBar)
                    {
                        float rv = ridePattern switch
                        {
                            1 => step % 4 == 2 ? 0.22f : 0f,
                            2 => step % 8 == 4 ? 0.25f : step % 8 == 0 ? 0.21f : step % 8 == 7 ? 0.14f : 0f,
                            _ => step == 0 ? 0.25f : step % 4 == 0 ? 0.21f : 0f,
                        };
                        if (rv > 0f)
                        {
                            bool bellHit = ridePattern == 3 && step == 0 && bar % 2 == 0;
                            var take = bellHit ? rideBellTake : rideRR.Next();
                            float rg = rv * (bellHit ? 1.15f : 1f) * (1f + ((float)rideHumanRng.NextDouble() * 2f - 1f) * 0.07f) * barSwell * kitGain;
                            StampMonoSample(drumL, drumR, take, idx + Ms(((float)rideHumanRng.NextDouble() * 2f - 1f) * 3f), rg, 0.32f);
                        }
                    }

                    if (openStep)
                    {
                        float v = (energy >= 3 ? 0.30f : 0.23f) * Vary(0.08f) * barSwell * hatThin;
                        hatEvents.Add((hIdx, true, v, 0.24f));
                    }
                    else if (hatStep && (energy >= 3 || step % 2 == 0))
                    {
                        float v = 0.25f * accent * Vary(0.10f) * (energy >= 3 ? 1f : 0.85f) * kitGain * hatThin;
                        hatEvents.Add((hIdx, false, v, hatPan));
                    }
                    else if (fourFloor && energy >= 3 && step % 2 == 1)
                    {
                        hatEvents.Add((hIdx, false, 0.09f * Vary(0.15f), 0.3f));
                    }

                    // --- Shaker top loop (swung, accented, slowly panning) ---
                    if (shakerTop && (energy >= 3 || gStyle is "afro_swing" or "amapiano" or "dembow" or "afrobeats" or "bossa_nova"))
                    {
                        float sv = (step % 4 == 2 ? 0.30f : step % 2 == 0 ? 0.22f : 0.15f) * Vary(0.12f) * barSwell * (gStyle == "bossa_nova" ? 0.7f : 1f);
                        float sPan = 0.38f + 0.12f * MathF.Sin((bar * 16 + step) * 0.19f);
                        StampMonoSample(drumL, drumR, shakerRR.Next(), idx + Ms(NextDrift() * 0.6f - 3f), sv, sPan); // shakers sit just ahead of the beat
                    }

                    // --- Hand percussion call-and-response (afro, dembow, bass house tops) ---
                    if (congas && energy >= (gStyle == "bass_house" ? 3 : 2))
                    {
                        int[] hi = gStyle switch { "afro_swing" => new[] { 6, 7, 14 }, "amapiano" => new[] { 6, 14 }, "dembow" => new[] { 3, 11 },
                                                   "afrobeats" => new[] { 2, 7, 15 }, "bossa_nova" => new[] { 4, 12 }, _ => new[] { 7, 15 } };
                        int[] lo = gStyle switch { "afro_swing" => new[] { 3, 10 },    "amapiano" => new[] { 10, 15 }, "dembow" => new[] { 7, 14 },
                                                   "afrobeats" => new[] { 6, 11 }, "bossa_nova" => new[] { 14 }, _ => new[] { 10 } };
                        float congaGain = gStyle == "bossa_nova" ? 0.55f : 1f;
                        if (Array.IndexOf(hi, step) >= 0 && rng.NextDouble() < 0.88)
                            StampMonoSample(drumL, drumR, TunedHit('H', bar, step), idx + Ms(NextDrift()), 0.30f * Vary(0.12f) * congaGain, -0.42f);
                        if (Array.IndexOf(lo, step) >= 0 && rng.NextDouble() < 0.85)
                            StampMonoSample(drumL, drumR, TunedHit('L', bar, step), idx + Ms(NextDrift()), 0.32f * Vary(0.12f) * congaGain, 0.36f);
                    }
                }

                // Brush sweeps: one circular stir per half bar, alternating sides, paused under fills
                if (brushKit && brushSweep != null && !InIntro(bar) && !(InBreak(bar) && !arr.BreakKickOnly))
                {
                    for (int hb = 0; hb < 2; hb++)
                    {
                        if ((full || half || fillBar) && hb == 1) continue;
                        int si = BeatToSample(bar * 4.0 + hb * 2.0) + Ms(NextDrift());
                        float sg = 0.17f * (energy >= 3 ? 1f : 0.82f) * PhraseVel(bar) * Vary(0.06f);
                        StampMonoSample(drumL, drumR, brushSweep, si, sg, hb == 0 ? -0.28f : 0.28f);
                        StampMonoSample(snareVerbL, snareVerbR, brushSweep, si, sg * 0.25f, 0f);
                    }
                }

                // Hat roll on beat 4: 32nds or 16th-triplets with a crescendo and a pan sweep
                if (rollThisBar)
                {
                    bool triplet = rng.NextDouble() < 0.5;
                    int hits = triplet ? 6 : 8;
                    for (int h = 0; h < hits; h++)
                    {
                        double bp = bar * 4.0 + 3.0 + h / (double)hits;
                        float x = h / (float)(hits - 1);
                        hatEvents.Add((BeatToSample(bp) + Ms(NextDrift() * 0.5f), false, (0.10f + 0.16f * x) * Vary(0.06f), -0.4f + 0.8f * x));
                    }
                }
            }

            // Open hats choke on the next closed hat
            hatEvents.Sort((a, b) => a.idx.CompareTo(b.idx));
            for (int i = 0; i < hatEvents.Count; i++)
            {
                var h = hatEvents[i];
                int maxLen = int.MaxValue;
                if (h.isOpen)
                {
                    for (int j = i + 1; j < hatEvents.Count; j++)
                    {
                        if (!hatEvents[j].isOpen && hatEvents[j].idx > h.idx)
                        {
                            maxLen = hatEvents[j].idx - h.idx + 180;
                            break;
                        }
                    }
                }
                StampMonoSample(drumL, drumR, h.isOpen ? hatORR.Next() : hatCRR.Next(), h.idx, h.gain * (brushKit ? 0.75f : 1f), h.pan, maxLen);
            }

            // 3. Bassline + comping, pre-planned sequentially then rendered in parallel across CPU cores
            int tonic = ((arr.KeySig * 7) % 12 + 12) % 12;
            List<int>? prevVoicing = null;
            bool hasSubLayer = edm && arr.Palette.BassType is "PluckSaw" or "OctSaw" or "Square" or "WonkBass" && gStyle != "hardstyle";
            string arpType = arr.Palette.PadType switch
            {
                "VitalWT" => "VitalWT",
                "ChipArp" => "ChipArp",
                "Marimba" => "Marimba",
                "VoxChop" => "VoxChop",
                "GlassBell" => "GlassBell",
                "SteelDrum" => "SteelDrum",
                "Kalimba" => "Kalimba",
                "MusicBox" => "MusicBox",
                "PizzStrings" => "PizzStrings",
                "Supersaw" or "OrganStab" or "SidechainPad" => "ProgPluck",
                _ => "PluckChords"
            };
            bool arpEnabled = edm && !arr.MuteBackingChords && arr.Palette.CompStyle != "BrokenArp";
            double arpStep = arr.Bpm <= 130 ? 0.25 : 0.5;

            string chordPad = arr.Palette.PadType;
            // Glass bell as a chord instrument is bright and busy; on about half of those tracks the chords move to a
            // soft Rhodes or warm pad and the glass bell plays a quiet top line instead
            bool glassOnTop = chordPad == "GlassBell" && !arr.MuteBackingChords && layerRng.NextDouble() < 0.5;
            if (glassOnTop) chordPad = layerRng.NextDouble() < 0.6 ? "Rhodes" : "WarmPad";
            string compPad = chordPad;
            bool rollKeys = chordPad is "FeltPiano" or "Rhodes" or "Wurli" or "TapeKeys" or "FMKeys" or "DrawbarOrgan"
                                     or "GlassBell" or "MusicBox" or "Kalimba" or "Marimba" or "SteelDrum";
            bool padLoose = chordPad is "WarmPad" or "ShimmerPad" or "StringEnsemble" or "ChoirAah" or "Flugel" or "TapeSynth"
                                     or "DarkPad" or "Supersaw" or "SynthBrass" or "VitalWT" or "MultiSample";

            // --- Extra pad layers: occasionally 1-2 sustained pads under the main comp (3 pads at most) ---
            string[] layerFamily = gStyle == "ambient_cinematic" ? new[] { "StringEnsemble", "ShimmerPad", "ChoirAah", "WarmPad" }
                : gStyle is "hardstyle" or "hard_4floor" or "edm_4otfloor" or "prog_house" ? new[] { "Supersaw", "WarmPad", "ShimmerPad", "StringEnsemble" }
                : edm ? new[] { "WarmPad", "ShimmerPad", "DarkPad", "StringEnsemble", "ChoirAah", "TapeSynth" }
                : gStyle is "bedroom_pop" or "chill_lofi" ? new[] { "TapeSynth", "WarmPad", "StringEnsemble" }
                : gStyle is "afrobeats" or "afro_swing" or "amapiano" or "dembow" ? new[] { "WarmPad", "StringEnsemble", "ChoirAah" }
                : new[] { "StringEnsemble", "WarmPad", "ChoirAah", "Flugel" };
            var layerPads = new List<string>();
            double layerChance = gStyle == "ambient_cinematic" ? 0.60 : edm ? 0.38 : 0.30;
            int layerCount = arr.MuteBackingChords ? 0 : layerRng.NextDouble() < layerChance ? (layerRng.NextDouble() < 0.33 ? 2 : 1) : 0;
#if DEV_TOOLS
            if (DevArg("--layers") is string layArg && int.TryParse(layArg, out int forcedLayers)) layerCount = Math.Clamp(forcedLayers, 0, 2);
#endif
            var famPool = layerFamily.Where(t => t != chordPad).OrderBy(_ => layerRng.Next()).ToList();
            for (int i = 0; i < layerCount && i < famPool.Count; i++) layerPads.Add(famPool[i]);
            double lsr = layerRng.NextDouble();
            int layerSection = gStyle == "ambient_cinematic" ? 0 : lsr < 0.55 ? 1 : lsr < 0.80 ? 2 : 0;  // whole / energy-3 / phrase B-halves
            bool LayerOn(int bar, int li)
            {
                bool sec = layerSection == 0 || (layerSection == 1 ? Energy(bar) >= 3 : bar % 4 >= 2);
                return sec && (li == 0 || Energy(bar) >= 3 || gStyle == "ambient_cinematic");
            }

            // --- Subtle lead: a quiet counter-melody on some tracks ---
            string[] leadFamily = gStyle == "ambient_cinematic" ? new[] { "BellLead", "SineLead", "TriLead", "GlassLead" }
                : gStyle is "hardstyle" or "hard_4floor" ? new[] { "SoftSaw", "PluckLead" }
                : gStyle is "afrobeats" or "afro_swing" or "amapiano" or "dembow" ? new[] { "PluckLead", "BellLead", "TriLead" }
                : edm ? new[] { "SoftSaw", "PluckLead", "BellLead", "SineLead" }
                : new[] { "TriLead", "BellLead", "SineLead", "GlassLead" };
            double leadChance = arr.MuteBackingChords ? 0 : gStyle == "ambient_cinematic" ? 0.55 : gStyle is "hardstyle" or "hard_4floor" ? 0.30 : 0.42;
            bool leadOn = layerRng.NextDouble() < leadChance;
            string leadType = leadFamily[layerRng.Next(leadFamily.Length)];
            if (layerRng.NextDouble() < 0.07) leadType = new[] { "SineLead", "TriLead", "BellLead", "PluckLead", "SoftSaw", "GlassLead" }[layerRng.Next(6)]; // wildcard
            if (leadType is "BellLead" or "GlassLead" && chordPad is "GlassBell" or "MusicBox")
                leadType = leadFamily.First(t => t is not ("BellLead" or "GlassLead"));   // keep the lead distinct from a bell comp
            if (glassOnTop) { leadOn = true; leadType = "GlassLead"; }
#if DEV_TOOLS
            if (DevArg("--lead") is string leadArg) { leadOn = leadArg != "none" && !arr.MuteBackingChords; if (leadOn) leadType = leadArg; }
#endif
            var leadNotes = leadOn ? PlanBackingLead(arr, bars, tonicPcKit, Energy, layerRng, gStyle)
                                   : new List<(double Beat, double Len, int Midi, float Vel)>();
            // --- Felt piano / Rhodes fills: now and then the keys player adds a little melody in the gaps ---
            var keysFillNotes = new List<(double Beat, double Len, int Midi, float Vel)>();
            if (compPad is "FeltPiano" or "Rhodes" or "Wurli" or "FMKeys" && !arr.MuteBackingChords)
            {
                double kfChance = leadOn ? 0.15 : 0.38;
                bool kfOn = layerRng.NextDouble() < kfChance;
#if DEV_TOOLS
                if (DevArg("--keysfill") is string kfArg) kfOn = kfArg == "on";
#endif
                if (kfOn)
                {
                    var leadBars = new HashSet<int>(leadNotes.Select(l => (int)(l.Beat / 4)));
                    keysFillNotes = PlanBackingLead(arr, bars, tonicPcKit, Energy, new Random(arr.Seed ^ 0x6E75), gStyle,
                                                    keysFill: true, barAllowed: b => !leadBars.Contains(b));
                }
            }
#if DEV_TOOLS
            Console.WriteLine($"[layers] keysfill={keysFillNotes.Count} ride={(rideOn ? $"p{ridePattern}/s{rideSection}" : "off")} pads={(layerPads.Count == 0 ? "none" : string.Join("+", layerPads))}"
                + $" lead={(leadOn ? $"{leadType}x{leadNotes.Count}" : "off")}");
#endif

            void RenderChordHitInto(float[] outL, float[] outR, List<int> voicing, double beatStart, int sampleOffset, float durationSec, float vel, bool strum, bool strumDown, Random r)
            {
                bool guitarStrum = strum && arr.Palette.PadType == "PluckGuitar";
                int baseStart = BeatToSample(beatStart) - sampleOffset
                              + (guitarStrum ? 0 : (int)((r.NextDouble() * 2.0 - 1.0) * 0.003 * MixSampleRate));
                if (baseStart < 0) baseStart = 0;
                int strumStepSamples = guitarStrum ? (int)((0.012 + r.NextDouble() * 0.010) * MixSampleRate) : 0;

                // Pitch rank of each voice (0 = lowest) so rolls go bottom-up and the top note can be voiced out
                int n = voicing.Count;
                int lo = int.MaxValue, hi = int.MinValue;
                foreach (int m in voicing) { lo = Math.Min(lo, m); hi = Math.Max(hi, m); }
                float softness = 1f - Math.Clamp(vel, 0f, 1f);

                for (int v = 0; v < n; v++)
                {
                    int order = strumDown ? (n - 1 - v) : v;
                    int rank = 0;
                    for (int w = 0; w < n; w++) if (voicing[w] < voicing[v] || (voicing[w] == voicing[v] && w < v)) rank++;
                    int voiceStart = baseStart + order * strumStepSamples;
                    if (!guitarStrum)
                    {
                        // Keys roll gently (wider when played softly); pads breathe in loosely; stabs stay tight
                        double ms = rollKeys ? rank * (5.0 + 9.0 * softness) + r.NextDouble() * 2.0
                                  : padLoose ? r.NextDouble() * (edm ? 4.0 : 12.0)
                                  : r.NextDouble() * 3.0;
                        voiceStart += (int)(ms * 0.001 * MixSampleRate);
                    }
                    float voicing01 = n > 2 && voicing[v] == hi ? 1.08f : n > 2 && voicing[v] != lo ? 0.86f : 1.0f;
                    float voiceVel = vel * voicing01 * (0.92f + (float)r.NextDouble() * 0.12f);
                    float pan = voicing.Count > 1 ? -0.45f + 0.90f * (v / (float)(voicing.Count - 1)) : 0f;
                    RenderPadVoice(outL, outR, voicing[v], voiceStart, durationSec, compPad, pan, voiceVel, r, activeWt, activeMs);
                }
            }

            int BassRootMidi(ChordStep ch)
            {
                int r = 36 + ((tonic + ch.SemitoneOffset) % 12); // C2..B2 (change 45 -> 39 if using the lower global window)
                if (r > 45) r -= 12;
                return r;
            }

            // Precompute voice-leading and per-segment seeds sequentially (sub-millisecond)
            var jobs = new List<(ChordStep ch, double startBeat, double lenBeats, double leadInPush, bool isPickup, bool isPassingFill, int? bassOffsetOverride, int bar, List<int>? voicing, TransitionFill? fill, int seed)>(bars * 2);
            void QueueSegment(ChordStep ch, ChordStep nextCh, double startBeat, double lenBeats, double leadInPush, bool isPickup, bool isPassingFill, int? bassOffsetOverride, int bar, bool suppressFill)
            {
                List<int>? voicing = null;
                if (!arr.MuteBackingChords)
                {
                    voicing = VoiceLeadChord(tonic, ColorChord(ch, gStyle, arr.Seed), prevVoicing);
                    prevVoicing = voicing;
                }

                var fill = PlanTransitionFill(BassRootMidi(ch), ch, nextCh, lenBeats,
                    bar, Energy(bar), suppressFill || isPickup || DrumLead(bar), phraseRng);
                jobs.Add((ch, startBeat, lenBeats, leadInPush, isPickup, isPassingFill, bassOffsetOverride, bar, voicing, fill, rng.Next()));
            }

            for (int bar = 0; bar < bars; bar++)
            {
                var slot = arr.SlotAtBar(bar);
                var nextBarCh = arr.ChordAtBar(loopMode ? (bar + 1) % bars : bar + 1);
                double barBeat0 = bar * 4.0;
                bool buildBar = FullBuild(bar) || HalfBuild(bar);

                double leadInPush = 0.0;
                if (bar > 0)
                {
                    var prevSlot = arr.SlotAtBar(bar - 1);
                    if (prevSlot.IsAnticipation && prevSlot.PickupBeat is >= 3.5 and < 3.99)
                        leadInPush = 4.0 - prevSlot.PickupBeat;
                }

                if (slot.IsAnticipation && slot.PickupBeat is >= 3.5 and < 3.99)
                {
                    QueueSegment(slot.Main, nextBarCh, barBeat0, slot.PickupBeat, leadInPush,
                        isPickup: false, isPassingFill: false, bassOffsetOverride: null, bar, suppressFill: true);
                }
                else if (slot.IsPassingFill && slot.Pickup != null && slot.PickupBeat is > 0.5 and < 3.9)
                {
                    QueueSegment(slot.Main, slot.Pickup, barBeat0, slot.PickupBeat, leadInPush,
                        isPickup: false, isPassingFill: false, bassOffsetOverride: null, bar, suppressFill: true);
                    QueueSegment(slot.Pickup, nextBarCh, barBeat0 + slot.PickupBeat, 4.0 - slot.PickupBeat, 0.0,
                        isPickup: true, isPassingFill: true, bassOffsetOverride: slot.BassOffsetOverride, bar, suppressFill: true);
                }
                else if (slot.Pickup != null && slot.PickupBeat is > 0.5 and < 3.9)
                {
                    // Restores normal Markov cadence split bars (e.g. ii -> V7 on beat 3)
                    QueueSegment(slot.Main, slot.Pickup, barBeat0, slot.PickupBeat, leadInPush,
                        isPickup: false, isPassingFill: false, bassOffsetOverride: null, bar, suppressFill: buildBar);
                    QueueSegment(slot.Pickup, nextBarCh, barBeat0 + slot.PickupBeat, 4.0 - slot.PickupBeat, 0.0,
                        isPickup: true, isPassingFill: false, bassOffsetOverride: null, bar, suppressFill: true);
                }
                else
                {
                    QueueSegment(slot.Main, nextBarCh, barBeat0, 4.0, leadInPush,
                        isPickup: false, isPassingFill: false, bassOffsetOverride: null, bar, suppressFill: buildBar);
                }
            }

            object mixLock = new();
            Parallel.For(0, jobs.Count, j =>
            {
                var (ch, startBeat, lenBeats, leadInPush, isPickup, isPassingFill, bassOffsetOverride, bar, voicing, fill, segSeed) = jobs[j];
                var localRng = new Random(segSeed);
                bool answer = bar % 4 == 1;
                int bassVar = answer ? bassAnswer : bassBase;
                int compVar = answer ? compAnswer : compBase;
                int arpVar = (arpBase + (answer ? 1 : 0)) % 6;
                bool sustained = arr.Palette.BassType is "Reese" or "GritSustain" or "AggroReese";
                bool rhythmicHouse = gStyle == "bass_house" || arr.Palette.BassType is "GritSustain" or "AggroReese";
                var bank = rhythmicHouse ? HousePhrases : OpenPhrases;
                int motif = (bassBase + (bar / 8) + (Energy(bar) >= 3 ? 2 : 0)) % bank.Length;
                var phrase = bank[(motif + (answer ? 1 : bar % 4 == 3 ? 2 : 0)) % bank.Length];
                int segStart = Math.Max(0, BeatToSample(startBeat - leadInPush));
                // 2.3 s covers the longest pad release (0.9 s x 2.3) so tails are never chopped at the segment edge
                int segEnd = Math.Min(totalSamples, BeatToSample(startBeat + lenBeats) + (int)(2.3 * MixSampleRate));
                int segLen = segEnd - segStart;
                if (segLen <= 0) return;

                int energy = Energy(bar);
                float[] bL = new float[segLen], bR = new float[segLen];
                float[]? pL = voicing != null ? new float[segLen] : null;
                float[]? pR = voicing != null ? new float[segLen] : null;
                bool segHasArp = arpEnabled && energy >= 3 && voicing != null;
                float[]? aL = segHasArp ? new float[segLen] : null;
                float[]? aR = segHasArp ? new float[segLen] : null;

                int LocalSample(double beatFromBar1) => BeatToSample(beatFromBar1) - segStart;

                int rootOffset = bassOffsetOverride ?? ch.SemitoneOffset;
                int rootMidi = 36 + ((tonic + rootOffset) % 12);
                if (rootMidi > 45) rootMidi -= 12; // (or 39 if using the lower global window)
                double bassLimit = fill != null ? fill.StartBeat : lenBeats;
                double compLimit = lenBeats;
                if (!isPickup && lenBeats >= 3.99 && DrumLead(bar))
                {
                    double stop = DrumTurn(bar) ? 3.0 : 3.5;
                    bassLimit = Math.Min(bassLimit, stop);
                    if (edm) compLimit = Math.Min(compLimit, stop); // acoustic chords ring through the fill

                }

                // --- Sub layer (stops cleanly where the fill begins) ---
                if (hasSubLayer)
                    RenderSubNote(bL, bR, rootMidi, LocalSample(startBeat - leadInPush), (float)(spb * (bassLimit + leadInPush - 0.04)), 0.42f);

                // --- Bass helper (automatically pushes beat-1 hits onto & of 4 when leadInPush > 0) ---
                string bt = arr.Palette.BassType;
                bool phraseEnd = bar % 4 == 3;
                double Sw(int step16) => step16 % 2 == 1 ? g.Swing * 0.125 : 0.0;
                void Bass(double offBeats, double lenB, int semi, float vel, double? wubPeriodBeats = null, bool allowPushShift = true)
                {
                    if (allowPushShift && leadInPush > 0.01 && Math.Abs(offBeats) < 0.01)
                    {
                        offBeats = -leadInPush;
                        lenB += leadInPush;
                    }
                    if (offBeats >= bassLimit - 0.05) return;
                    double d = Math.Min(lenB, bassLimit - offBeats - 0.03);
                    if (d <= 0.04) return;
                    double period = wubPeriodBeats ?? 1.0;
                    if (semi == 7 && !ch.Intervals.Contains(7)) semi = 0;
                    RenderBassNote(bL, bR, rootMidi + semi, LocalSample(startBeat + offBeats), (float)(d * spb), bt, localRng,
                        spb * period, vel * PhraseVel(bar) * (0.94f + (float)localRng.NextDouble() * 0.10f), rootMidi);
                }

                // Genre basslines: the new styles play an idiomatic part whatever bass voice the palette uses
                (double off, double len, int semi, float vel)[]? genreBass = lenBeats < 1.5 ? null : gStyle switch
                {
                    // Bass follows the kick (1, a of 2, & of 3) with a fifth pickup into the next bar
                    "boom_bap" => bassVar % 2 == 0
                        ? new[] { (0.0, 1.50, 0, 1.00f), (1.75, 0.60, 0, 0.84f), (2.5, 0.95, 0, 0.92f), (3.5, 0.40, phraseEnd ? 12 : 7, 0.80f) }
                        : new[] { (0.0, 0.90, 0, 1.00f), (1.75, 0.55, 0, 0.86f), (2.5, 0.70, 7, 0.88f), (3.25, 0.60, 12, 0.80f) },
                    // Long, behind-the-beat roots; the fifth and octave answer the kick's late figure
                    "neo_soul" => bassVar % 2 == 0
                        ? new[] { (0.0, 1.30, 0, 1.00f), (1.5, 0.60, 0, 0.82f), (2.25, 1.00, 7, 0.88f), (3.5, 0.40, 12, 0.76f) }
                        : new[] { (0.0, 0.70, 0, 1.00f), (0.75, 0.55, 12, 0.78f), (1.5, 1.10, 7, 0.88f), (3.0, 0.90, 0, 0.84f) },
                    // Classic bossa: root (dotted quarter), fifth on the & of 2 tied into 3, root pickup on the & of 4
                    "bossa_nova" => bassVar % 2 == 0
                        ? new[] { (0.0, 1.45, 0, 1.00f), (1.5, 0.45, 7, 0.82f), (2.0, 1.45, 7, 0.92f), (3.5, 0.45, 0, 0.80f) }
                        : new[] { (0.0, 1.45, 0, 1.00f), (1.5, 0.45, 0, 0.80f), (2.0, 0.95, 7, 0.92f), (3.0, 0.45, 7, 0.82f), (3.5, 0.45, 12, 0.80f) },
                    // Indie: either a held root with a pickup, or soft driving 8ths
                    "bedroom_pop" => bassVar % 2 == 0
                        ? new[] { (0.0, 1.80, 0, 1.00f), (2.0, 1.30, 0, 0.88f), (3.5, 0.40, 7, 0.78f) }
                        : Enumerable.Range(0, 8).Select(e => (e * 0.5, 0.42, e == 7 && phraseEnd ? 7 : 0, e % 2 == 0 ? 0.92f : 0.76f)).ToArray(),
                    // Hardstyle reverse bass: every offbeat between the kicks, octave flick at the phrase end
                    "hardstyle" => energy < 3
                        ? new[] { (0.0, 3.80, 0, 0.90f) }
                        : Enumerable.Range(0, 4).Select(b => (b + 0.5, 0.46, phraseEnd && b == 3 ? 12 : 0, 1.00f)).ToArray(),
                    // Deep dubstep: one long sub drop, a late pickup and lots of space
                    "deep_dubstep" => energy < 3
                        ? new[] { (0.0, 3.80, 0, 0.92f) }
                        : bassVar % 2 == 0
                            ? new[] { (0.0, 1.60, 0, 1.00f), (2.75, 0.70, 0, 0.86f), (3.5, 0.45, 12, 0.76f) }
                            : new[] { (0.0, 2.60, 0, 1.00f), (3.0, 0.90, 7, 0.84f) },
                    // Afrobeats: bouncing root-octave figure locked to the kick and congas
                    "afrobeats" => bassVar % 2 == 0
                        ? new[] { (0.0, 0.70, 0, 1.00f), (0.75, 0.40, 0, 0.80f), (1.5, 0.50, 7, 0.86f), (2.5, 0.65, 0, 0.94f), (3.25, 0.50, 12, 0.84f) }
                        : new[] { (0.0, 1.00, 0, 1.00f), (1.5, 0.40, 0, 0.82f), (2.0, 0.40, 12, 0.84f), (2.75, 0.60, 7, 0.88f), (3.5, 0.40, 0, 0.80f) },
                    // Ambient: one whole-note root per chord
                    "ambient_cinematic" => new[] { (0.0, 3.90, 0, 0.82f) },
                    // Funk: syncopated 16th octave pops, dead space on the backbeat
                    "funk_pocket" => bassVar % 2 == 0
                        ? new[] { (0.0, 0.45, 0, 1.00f), (0.75, 0.20, 0, 0.78f), (1.5, 0.20, 12, 0.90f), (1.75, 0.20, 0, 0.80f), (2.5, 0.45, 7, 0.92f), (3.25, 0.20, 12, 0.86f), (3.5, 0.40, 0, 0.88f) }
                        : new[] { (0.0, 0.70, 0, 1.00f), (1.0, 0.20, 12, 0.82f), (1.25, 0.20, 0, 0.78f), (2.0, 0.45, 0, 0.92f), (2.75, 0.20, 7, 0.84f), (3.0, 0.20, 12, 0.88f), (3.75, 0.20, 0, 0.80f) },
                    // Chill garage: two-step sub (1 and the & of 3) with a skippy ghost
                    "chill_ukg" => new[] { (0.0, 0.95, 0, 1.00f), (1.75, 0.45, 0, 0.80f), (2.5, 1.00, 0, 0.94f), (3.5, 0.40, bassVar % 2 == 0 ? 7 : 12, 0.80f) },
                    _ => null,
                };

                if (isPassingFill || lenBeats <= 1.0)
                    Bass(0, lenBeats, 0, 0.92f);
                else if (genreBass != null)
                {
                    foreach (var (off, len, semi, v) in genreBass)
                        Bass(off + Sw((int)Math.Round(off * 4.0)), len, semi, v);
                }
                else if (bt is "PluckSaw" or "OctSaw")
                {
                    if (bassVar == 0) // Driving 8th octaves
                    {
                        int eighths = Math.Max(1, (int)Math.Round(lenBeats * 2.0));
                        for (int e = 0; e < eighths; e++)
                        {
                            bool offBeat = e % 2 == 1;
                            if (energy >= 3 && phraseEnd && e == eighths - 1)
                            {
                                Bass(e * 0.5, 0.22, 12, 0.85f);
                                Bass(e * 0.5 + 0.25 + Sw(1), 0.22, 7, 0.80f);
                                continue;
                            }
                            int semi = (bt == "OctSaw" || energy >= 3) && offBeat ? 12
                                     : (eighths >= 6 && e == eighths - 2) ? 7 : 0;
                            Bass(e * 0.5, 0.40, semi, offBeat ? 0.84f : 1.0f);
                        }
                    }
                    else if (bassVar == 1) // Pumping offbeat 8ths (leaves beat 1 open for the kick)
                    {
                        if (leadInPush > 0.01) Bass(-leadInPush, leadInPush * 0.85, 0, 0.90f, allowPushShift: false);
                        int beats = (int)Math.Ceiling(lenBeats - 0.01);
                        for (int b = 0; b < beats; b++)
                            Bass(b + 0.5, 0.42, (energy >= 3 && b == beats - 1) ? 12 : 0, 0.95f);
                    }
                    else if (bassVar == 2) // 3-3-2 dotted-8th dance bounce
                    {
                        (double off, double dur, int semi)[] pat = phraseEnd
                            ? new[] { (0.0, 0.65, 0), (0.75, 0.65, 0), (1.5, 0.65, 12), (2.25, 0.60, 0), (3.0, 0.40, 7), (3.5, 0.40, 12) }
                            : new[] { (0.0, 0.65, 0), (0.75, 0.65, 0), (1.5, 0.85, 0), (2.5, 0.65, 12), (3.25, 0.60, 7) };
                        foreach (var (off, dur, semi) in pat) Bass(off, dur, semi, off == 0 ? 1.0f : 0.88f);
                    }
                    else // Galloping 16th-8th pump
                    {
                        int beats = (int)Math.Ceiling(lenBeats - 0.01);
                        for (int b = 0; b < beats; b++)
                        {
                            Bass(b, 0.38, 0, 0.96f);
                            Bass(b + 0.5, 0.20, 0, 0.78f);
                            Bass(b + 0.75 + Sw(3), 0.20, (energy >= 3 && b % 2 == 1) ? 12 : 0, 0.86f);
                        }
                    }
                }
                else if (bt is "HouseBass" or "WonkBass" or "DonkFM")
                {
                    if (leadInPush > 0.01) Bass(-leadInPush, leadInPush * 0.85, 0, 0.92f, allowPushShift: false);
                    (int step, int len, int semi)[] pat = energy < 3
                        ? bassVar % 2 == 0
                            ? new[] { (2, 2, 0), (6, 2, 0), (10, 2, 0), (14, 2, 0) }
                            : new[] { (0, 2, 0), (6, 2, 0), (10, 2, 0), (14, 2, 7) }
                        : phraseEnd
                            ? new[] { (2, 1, 0), (3, 1, 12), (6, 2, 0), (10, 1, 0), (11, 1, 12), (13, 1, 7), (14, 1, 12), (15, 1, 0) }
                            : bassVar switch
                            {
                                0 => bar % 2 == 0
                                    ? new[] { (2, 2, 0), (6, 1, 0), (7, 1, 12), (10, 2, 0), (14, 1, 0), (15, 1, 7) }
                                    : new[] { (2, 2, 0), (5, 1, 0), (6, 2, 12), (10, 2, 0), (13, 1, 0), (14, 2, 0) },
                                1 => new[] { (0, 2, 0), (3, 2, 0), (6, 2, 12), (10, 2, 0), (13, 1, 7), (14, 2, 0) }, // 3-3-2 wonk
                                2 => new[] { (2, 2, 0), (7, 1, 0), (8, 2, 7), (11, 2, 12), (14, 2, 0) },             // Skippy UKG pocket
                                _ => new[] { (2, 3, 0), (6, 2, 0), (11, 2, 12), (14, 2, 7) },                        // Sparse heavy club
                            };
                    double gate = bt == "DonkFM" ? 0.80 : 0.86;
                    foreach (var (st, len, semi) in pat)
                        Bass(st * 0.25 + Sw(st), len * 0.25 * gate, semi, st % 4 == 2 ? 1.0f : 0.88f, allowPushShift: false);
                }
                else if (bt == "RollingBass")
                {
                    int beats = (int)Math.Ceiling(lenBeats - 0.01);
                    for (int b = 0; b < beats; b++)
                    {
                        if (energy < 3) { Bass(b + 0.5, 0.40, 0, 0.92f); continue; }
                        bool last = b == beats - 1 && phraseEnd;
                        if (bassVar == 0) // Classic 3x16th roll
                        {
                            Bass(b + 0.25, 0.21, 0, 0.72f);
                            Bass(b + 0.50, 0.21, last ? 12 : 0, 0.90f);
                            Bass(b + 0.75, 0.21, last ? 7 : 0, 0.80f);
                        }
                        else if (bassVar == 1) // Syncopated 16th-rest-16th bounce
                        {
                            Bass(b + 0.25, 0.22, 0, 0.78f);
                            Bass(b + 0.75, 0.22, last ? 12 : 0, 0.92f);
                        }
                        else if (bassVar == 2) // Offbeat 8th + 16th pickup
                        {
                            Bass(b + 0.50, 0.22, 0, 0.92f);
                            Bass(b + 0.75, 0.20, last ? 7 : (b % 2 == 1 ? 12 : 0), 0.82f);
                        }
                        else // Alternating held push + roll
                        {
                            if (b % 2 == 0) Bass(b, 0.80, 0, 0.96f);
                            else { Bass(b + 0.25, 0.21, 0, 0.76f); Bass(b + 0.50, 0.21, 0, 0.90f); Bass(b + 0.75, 0.21, last ? 12 : 7, 0.84f); }
                        }
                    }
                }
                else if (bt is "FunkFM" or "LogDrum" or "FingerBass")
                {
                    bool isLog = bt == "LogDrum";
                    (int step, double dur, int semi, float vel)[] pat = energy < 3 && isLog
                        ? bassVar % 2 == 0
                            ? new[] { (0, 1.40, 0, 0.85f), (10, 0.90, 0, 0.72f), (14, 0.55, 7, 0.68f) }
                            : new[] { (2, 0.90, 0, 0.82f), (8, 1.10, 0, 0.80f), (14, 0.50, 12, 0.70f) }
                        : phraseEnd
                            ? new[] { (0, 0.65, 0, 1.00f), (3, 0.45, 12, 0.88f), (6, 0.55, 7, 0.92f), (10, 0.45, 0, 0.96f), (12, 0.26, 12, 0.84f), (13, 0.26, 7, 0.86f), (14, 0.26, 12, 0.92f), (15, 0.30, 0, 0.98f) }
                            : bassVar switch
                            {
                                0 => new[] { (0, 0.65, 0, 1.00f), (3, 0.50, 0, 0.84f), (6, 0.65, 7, 0.92f), (10, 0.55, 12, 0.90f), (13, 0.45, 7, 0.82f) },
                                1 => new[] { (0, 0.75, 0, 1.00f), (6, 0.60, 0, 0.90f), (8, 0.45, 12, 0.84f), (11, 0.65, 0, 0.96f), (14, 0.50, 7, 0.86f) },
                                2 => new[] { (2, 0.55, 0, 0.92f), (6, 0.55, 7, 0.88f), (10, 0.70, 0, 0.96f), (14, 0.45, 12, 0.88f) }, // Delayed beat-1 pocket
                                _ => new[] { (0, 0.50, 0, 1.00f), (3, 0.50, 12, 0.86f), (7, 0.45, 0, 0.84f), (10, 0.60, 7, 0.92f), (14, 0.45, 0, 0.88f) },
                            };
                    foreach (var (st, dur, semi, v) in pat)
                        Bass(st * 0.25 + Sw(st), dur, semi, v);
                }
                else if (sustained)
                {
                    if (lenBeats < 1.5)
                        Bass(0, lenBeats, 0, 0.94f);
                    else
                    {
                        // A pushed chord needs an audible pickup even for an offbeat motif.
                        if (phrase.Bass[0] == '.' && leadInPush > 0.01)
                            Bass(-leadInPush, leadInPush, 0, 0.9f, allowPushShift: false);
                        for (int st = 0; st < phrase.Bass.Length; st++)
                        {
                            char symbol = phrase.Bass[st];
                            if (symbol is '.' or '-') continue;
                            int endStep = st + 1;
                            while (endStep < phrase.Bass.Length && phrase.Bass[endStep] == '-') endStep++;
                            int semi = symbol == 'O' ? 12 : symbol == 'F' && ch.Intervals.Contains(7) ? 7 : 0;
                            double onset = st * 0.25 + Sw(st);
                            double gate = (endStep * 0.25 - onset) * (rhythmicHouse ? 0.84 : 0.93);
                            Bass(onset, gate, semi, st % 2 == 0 ? 1f : 0.86f);
                        }
                    }
                }
                else if (bt is "LiquidWub" or "DeepWobble" or "PulseWub" or "GrowlWub")
                {
                    var hits = new List<(double off, double len, int semi)>();
                    if (energy < 3)
                    {
                        if (bassVar % 2 == 0) { hits.Add((0, 2, 0)); hits.Add((2, 2, bar % 2 == 1 ? 7 : 0)); }
                        else { hits.Add((0, 1.5, 0)); hits.Add((1.5, 1.5, 0)); hits.Add((3, 1, 7)); }
                    }
                    else
                    {
                        int variant = phraseEnd ? 4 : (bassVar + (bar % 2 == 1 ? 1 : 0)) % 4;
                        switch (variant)
                        {
                            case 0: for (int b = 0; b < 4; b++) hits.Add((b, 1, 0)); break;
                            case 1: hits.Add((0, 0.75, 0)); hits.Add((0.75, 0.75, 0)); hits.Add((1.5, 1.0, 0)); hits.Add((2.5, 0.75, 12)); hits.Add((3.25, 0.75, 7)); break; // 3-3-2 wubs
                            case 2: hits.Add((0, 1, 0)); hits.Add((1, 1, 0));
                                    for (int k = 0; k < 3; k++) hits.Add((2 + k / 3.0, 1 / 3.0, k == 2 ? 12 : 0));
                                    hits.Add((3, 1, 0)); break;
                            case 3: hits.Add((0, 1.5, 0)); hits.Add((1.5, 0.5, 12)); hits.Add((2, 1, 0)); hits.Add((3, 0.5, 7)); hits.Add((3.5, 0.5, 0)); break; // Halftime swing
                            default:
                                hits.Add((0, 1, 0)); hits.Add((1, 1, 0)); hits.Add((2, 0.5, 0)); hits.Add((2.5, 0.5, 7));
                                for (int k = 0; k < 4; k++) hits.Add((3 + k * 0.25, 0.25, k >= 2 ? 12 : 0));
                                break;
                        }
                    }
                    foreach (var (off, len, semi) in hits)
                        Bass(off, len * 0.86, semi, off % 1.0 == 0 ? 1.0f : 0.88f, wubPeriodBeats: len);
                }
                else if (bt == "Acid303" && energy >= 3)
                {
                    int sixteenths = Math.Max(1, (int)Math.Round(lenBeats * 4.0));
                    int[] figure = bassVar switch
                    {
                        0 => new[] { 0, 0, 12, 0, 7, 0, 12, 10 },
                        1 => new[] { 0, 12, 0, 7, 0, 12, 10, 7 },
                        2 => new[] { 0, 0, 7, 12, 0, 0, 10, 12 },
                        _ => new[] { 0, 12, 12, 0, 7, 0, 0, 10 },
                    };
                    int restStep = bassVar == 1 ? 5 : bassVar == 2 ? 6 : 3;
                    for (int s16 = 0; s16 < sixteenths; s16++)
                    {
                        if (s16 % 8 == restStep) continue;
                        float accent = s16 % 4 == 2 ? 1.0f : s16 % 4 == 0 ? 0.92f : 0.74f;
                        Bass(s16 * 0.25 + Sw(s16), 0.20, figure[s16 % figure.Length], accent);
                    }
                }
                else // WarmSub, TriSub, AcousticBass, Square, or Acid303 in groove bars
                {
                    if (lenBeats < 2.5)
                    {
                        Bass(0, Math.Max(0.7, lenBeats - 0.12), 0, 1.0f);
                    }
                    else if (bassVar == 0) // Classic 1 + 3&
                    {
                        Bass(0, 2.25, 0, 1.0f);
                        Bass(2.5, 1.30, phraseEnd ? 12 : 7, 0.88f);
                    }
                    else if (bassVar == 1) // Syncopated 1, 2&, 4
                    {
                        Bass(0, 1.35, 0, 1.0f);
                        Bass(1.5, 1.35, 0, 0.86f);
                        Bass(3.0, 0.85, 7, 0.90f);
                    }
                    else if (bassVar == 2) // Walking root-fifth-octave pulse
                    {
                        Bass(0, 0.90, 0, 1.0f);
                        Bass(1.0, 0.90, 7, 0.84f);
                        Bass(2.0, 0.90, 0, 0.92f);
                        Bass(3.0, 0.85, phraseEnd ? 12 : 7, 0.86f);
                    }
                    else // Deep sustained hold + late pickup
                    {
                        Bass(0, 3.25, 0, 1.0f);
                        Bass(3.5 + Sw(2), 0.42, 7, 0.85f);
                    }
                }

                if (fill != null)
                {
                    foreach (var fn in fill.BassNotes)
                    {
                        double sw = Sw((int)Math.Round(fn.OffsetBeats * 4.0));
                        double pos = startBeat + fn.OffsetBeats + sw;
                        float durSec = (float)(Math.Min(fn.LenBeats * 0.90, lenBeats - fn.OffsetBeats - sw) * spb);
                        if (hasSubLayer)
                            RenderSubNote(bL, bR, fn.Midi, LocalSample(pos), durSec, 0.42f * fn.Vel);
                        RenderBassNote(bL, bR, fn.Midi, LocalSample(pos), durSec, bt, localRng, spb * fn.LenBeats, fn.Vel, rootMidi);
                    }
                }

                // --- Voice-led comping / pads / drop arp ---
                if (voicing != null && pL != null && pR != null)
                {
                    // --- Drop arp: 6 syncopated gate masks x 4 pitch directions ---
                    if (segHasArp && aL != null && aR != null)
                    {
                        var up = voicing.Select(p => p + 12).ToList();
                        var seq = new List<int>();
                        if (arpDir == 0) // Up-down
                        {
                            seq.AddRange(up);
                            for (int k = up.Count - 2; k >= 1; k--) seq.Add(up[k]);
                        }
                        else if (arpDir == 1) // Ascending
                        {
                            seq.AddRange(up);
                        }
                        else if (arpDir == 2) // Descending
                        {
                            for (int k = up.Count - 1; k >= 0; k--) seq.Add(up[k]);
                        }
                        else // Broken 1-3-2-4
                        {
                            for (int k = 0; k < up.Count; k += 2) seq.Add(up[k]);
                            for (int k = 1; k < up.Count; k += 2) seq.Add(up[k]);
                        }
                        if (seq.Count == 0) seq.AddRange(up);

                        bool[][] masks =
                        {
                            new[] { true, false, true, true, false, true, true, false, true, false, true, true, false, true, true, true },
                            new[] { true, false, true, false, true, true, false, true, true, false, true, false, true, true, true, true },
                            new[] { false, false, true, false, true, false, true, true, false, false, true, false, true, false, true, false }, // Off-beat-1 shimmer
                            new[] { true, true, false, true, false, true, true, false, true, true, false, true, false, true, false, true },   // Dotted-8th cascade
                            new[] { true, false, false, true, false, false, true, false, true, false, false, true, false, true, true, false }, // 3-3-2 trance gate
                            new[] { false, true, true, false, false, true, true, false, false, true, true, false, true, false, true, true },   // Skippy UKG/future arp
                        };
                        bool[] mask = masks[(arpVar + (phraseEnd ? 1 : 0)) % masks.Length];

                        int steps = Math.Max(1, (int)Math.Round(lenBeats / arpStep));
                        int noteIdx = 0;
                        for (int s = 0; s < steps; s++)
                        {
                            if (s * arpStep >= Math.Min(compLimit, bassLimit) - 0.05) break;
                            if (DrumLead(bar) && startBeat + s * arpStep >= bar * 4.0 + 3.0) break;
                            double at = startBeat + s * arpStep;
                            int pos16 = (int)Math.Round((at % 4.0) / 0.25) & 15;
                            if (arpStep < 0.3 && !mask[pos16]) continue;
                            if (sustained && rhythmicHouse && lenBeats >= 3.99 && leadInPush < 0.01 &&
                                (phrase.Bass[pos16] != '.' || phrase.Chords[pos16] == 'X')) continue;
                            bool onBeat = pos16 % 4 == 0;
                            float vel = (onBeat ? 0.96f : pos16 % 2 == 0 ? 0.74f : 0.62f) * (0.92f + 0.08f * (float)localRng.NextDouble());
                            float pan = (noteIdx % 2 == 0) ? -0.3f : 0.3f;
                            double swingOff = arpStep < 0.3 ? Sw(pos16) : 0.0;
                            float gate = (float)(spb * arpStep * (onBeat ? 0.85 : 0.55));
                            RenderPadVoice(aL, aR, seq[noteIdx % seq.Count], LocalSample(at + swingOff),
                                gate, arpType, pan, vel, localRng, activeWt, activeMs);
                            noteIdx++;
                        }
                    }

                    // Helper that respects anticipated chords (-leadInPush) and bar swing
                    void CompHit(List<int> vList, double off, double dur, float vel, bool strum, bool down = false, bool applySwing = false)
                    {
                        if (leadInPush > 0.01 && Math.Abs(off) < 0.01)
                        {
                            off = -leadInPush;
                            dur += leadInPush;
                        }
                        if (off >= compLimit - 0.10) return;
                        double sw = applySwing && off >= 0 ? Sw((int)Math.Round(off * 4.0)) : 0.0;
                        float d = (float)(Math.Min(dur, compLimit - off - sw - 0.04) * spb);
                        if (d <= 0.04f) return;
                        RenderChordHitInto(pL, pR, vList, startBeat + off + sw, segStart, d, vel * PhraseVel(bar), strum, down, localRng);
                    }

                    if (isPassingFill || lenBeats <= 1.0)
                    {
                        CompHit(voicing, 0.0, lenBeats * 0.92, 0.90f, strum: false);
                    }
                    else if (sustained && rhythmicHouse && lenBeats >= 3.99 && leadInPush < 0.01)
                    {
                        // Let a slow pad bloom longer than a percussive chord stab.
                        bool pad = arr.Palette.CompStyle == "SidechainPad";
                        for (int st = 0; st < phrase.Chords.Length; st++)
                        {
                            if (phrase.Chords[st] != 'X' || st * 0.25 >= bassLimit) continue;
                            CompHit(voicing, st * 0.25, pad ? 0.86 : 0.31, 0.88f,
                                strum: false, applySwing: true);
                        }
                    }
                    else {
                        switch (arr.Palette.CompStyle)
                        {
                            case "BrokenArp":
                                {
                                    var seq = new List<int>();
                                    if (compVar == 0) { seq.AddRange(voicing); if (voicing.Count >= 3) for (int k = voicing.Count - 2; k >= 1; k--) seq.Add(voicing[k]); }
                                    else if (compVar == 1) seq.AddRange(voicing);
                                    else if (compVar == 2) for (int k = voicing.Count - 1; k >= 0; k--) seq.Add(voicing[k]);
                                    else { for (int k = 0; k < voicing.Count; k += 2) seq.Add(voicing[k]); for (int k = 1; k < voicing.Count; k += 2) seq.Add(voicing[k]); }
                                    if (seq.Count == 0) seq.AddRange(voicing);

                                    // Variant 3 uses a syncopated 3-3-2 pluck rhythm instead of straight 8ths
                                    double[] offs = compVar == 3
                                        ? new[] { 0.0, 0.75, 1.5, 2.0, 2.75, 3.5 }
                                        : Enumerable.Range(0, Math.Max(1, (int)Math.Round(lenBeats * 2.0))).Select(e => e * 0.5).ToArray();
                                    for (int e = 0; e < offs.Length; e++)
                                    {
                                        double off = offs[e];
                                        if (leadInPush > 0.01 && e == 0) off = -leadInPush;
                                        if (off >= compLimit - 0.1) break;
                                        int p = seq[e % seq.Count] + (e >= seq.Count && arr.Palette.PadType == "ChipArp" ? 12 : 0);
                                        float vel = (e % 4 == 0) ? 1.0f : (e % 2 == 0) ? 0.84f : 0.68f;
                                        float pan = -0.35f + 0.70f * ((e % seq.Count) / (float)Math.Max(1, seq.Count - 1));
                                        RenderPadVoice(pL, pR, p, LocalSample(startBeat + off), (float)(spb * 0.42), compPad, pan, vel, localRng, activeWt, activeMs);
                                    }
                                    break;
                                }
                            case "NeoSoul":
                                {
                                    (double off, double dur, float vel, bool down)[] pattern = compVar switch
                                    {
                                        0 => new[] { (0.0, 1.40, 1.00f, isPickup), (1.5, 1.30, 0.78f, false), (3.0, 0.88, 0.70f, true) },
                                        1 => new[] { (0.5, 1.35, 0.92f, false), (2.0, 1.25, 0.86f, false), (3.5, 0.45, 0.76f, true) },     // Delayed & of 1 entry
                                        2 => new[] { (1.0, 1.35, 0.94f, false), (2.5, 0.85, 0.78f, false), (3.5, 0.45, 0.82f, true) },     // Backbeat beat-2 soul entry
                                        _ => new[] { (0.0, 2.20, 0.96f, false), (2.5, 1.35, 0.82f, true) },                                // Sparse floating pocket
                                    };
                                    if (leadInPush > 0.01 && pattern[0].off > 0.01)
                                        CompHit(voicing, -leadInPush, leadInPush * 1.4, 0.94f, strum: true, down: false);
                                    foreach (var (off, dur, vel, down) in pattern)
                                        CompHit(voicing, off, dur, vel, strum: true, down: down, applySwing: true);
                                    break;
                                }
                            case "OffbeatStabs":
                                {
                                    var pattern = compVar switch
                                    {
                                        0 => new List<(double off, double dur, float vel)> { (0.5, 0.30, 0.95f), (1.5, 0.28, 0.82f), (2.5, 0.30, 0.92f), (3.5, 0.26, 0.80f) },
                                        1 => new List<(double off, double dur, float vel)> { (0.5, 0.34, 0.96f), (2.0, 0.26, 0.78f), (2.5, 0.32, 0.92f), (3.75, 0.20, 0.85f) },
                                        2 => new List<(double off, double dur, float vel)> { (1.0, 0.32, 0.94f), (2.5, 0.30, 0.88f), (3.5, 0.28, 0.84f) }, // Dub skank on 2
                                        _ => new List<(double off, double dur, float vel)> { (0.75, 0.30, 0.95f), (1.5, 0.30, 0.88f), (2.75, 0.28, 0.90f), (3.5, 0.26, 0.82f) },
                                    };
                                    if (leadInPush > 0.01)
                                        CompHit(voicing, -leadInPush, leadInPush * 0.9, 0.92f, strum: false);
                                    if (energy >= 3 && compVar == 0) pattern.Insert(3, (3.25, 0.16, 0.70f));
                                    if (phraseEnd) pattern.Add((3.75, 0.20, 0.86f));
                                    foreach (var (off, dur, vel) in pattern)
                                        CompHit(voicing, off, dur, vel, strum: false, applySwing: true);
                                    break;
                                }
                            case "HouseStabs":
                            case "SyncStabs":
                            case "FutureChops":
                                {
                                    (double off, double dur, float vel)[] pattern;
                                    if (arr.Palette.CompStyle == "HouseStabs")
                                    {
                                        pattern = (compVar, phraseEnd) switch
                                        {
                                            (0, false) => new[] { (0.0, 0.50, 1.00f), (0.75, 0.50, 0.88f), (1.50, 0.65, 0.94f), (2.50, 0.50, 0.85f), (3.25, 0.55, 0.92f) },
                                            (1, false) => new[] { (0.50, 0.42, 0.95f), (1.50, 0.42, 0.88f), (2.25, 0.35, 0.82f), (3.00, 0.40, 0.90f), (3.50, 0.40, 0.92f) }, // Skips beat 1
                                            (2, false) => new[] { (0.75, 0.55, 0.96f), (1.50, 0.60, 0.90f), (2.75, 0.50, 0.86f), (3.50, 0.42, 0.90f) },                      // Late dotted-8th push
                                            (3, false) => new[] { (0.0, 0.45, 0.98f), (1.50, 0.45, 0.86f), (2.50, 0.60, 0.92f) },                                            // Sparse classic house
                                            _          => new[] { (0.0, 0.50, 1.00f), (0.75, 0.50, 0.88f), (1.50, 0.50, 0.90f), (2.25, 0.20, 0.76f), (2.50, 0.40, 0.88f), (3.00, 0.22, 0.80f), (3.50, 0.40, 0.94f) },
                                        };
                                    }
                                    else if (arr.Palette.CompStyle == "SyncStabs")
                                    {
                                        pattern = (compVar, phraseEnd) switch
                                        {
                                            (0, false) => new[] { (0.0, 0.42, 1.00f), (1.0, 0.30, 0.72f), (1.75, 0.52, 0.92f), (2.75, 0.40, 0.82f), (3.50, 0.36, 0.76f) },
                                            (1, false) => new[] { (0.50, 0.32, 0.92f), (1.25, 0.28, 0.78f), (2.00, 0.40, 0.94f), (3.25, 0.32, 0.86f) }, // Off-beat-1 funk
                                            (2, false) => new[] { (1.00, 0.35, 0.96f), (1.75, 0.32, 0.82f), (3.00, 0.35, 0.94f), (3.50, 0.30, 0.80f) }, // Backbeat 2 & 4
                                            (3, false) => new[] { (0.0, 0.32, 0.96f), (0.75, 0.32, 0.84f), (2.25, 0.36, 0.90f), (3.00, 0.36, 0.86f) },
                                            _          => new[] { (0.0, 0.42, 1.00f), (0.75, 0.24, 0.70f), (1.50, 0.40, 0.88f), (2.50, 0.30, 0.80f), (3.00, 0.22, 0.74f), (3.25, 0.22, 0.80f), (3.75, 0.20, 0.86f) },
                                        };
                                    }
                                    else // FutureChops
                                    {
                                        pattern = energy < 3
                                            ? compVar % 2 == 0
                                                ? new[] { (0.0, 1.40, 0.90f), (1.5, 0.45, 0.75f), (2.0, 1.80, 0.85f) }
                                                : new[] { (0.5, 1.30, 0.88f), (2.0, 1.60, 0.86f) }
                                            : phraseEnd
                                                ? new[] { (0.0, 0.45, 1.00f), (0.75, 0.45, 0.85f), (1.5, 0.45, 0.92f), (2.5, 0.22, 0.80f), (2.75, 0.22, 0.80f), (3.0, 0.22, 0.86f), (3.25, 0.22, 0.90f), (3.5, 0.40, 1.00f) }
                                                : compVar switch
                                                {
                                                    0 => new[] { (0.0, 0.45, 1.00f), (0.75, 0.45, 0.85f), (1.5, 0.45, 0.92f), (2.25, 0.22, 0.75f), (2.5, 0.45, 0.90f), (3.25, 0.30, 0.82f), (3.75, 0.20, 0.70f) },
                                                    1 => new[] { (0.5, 0.45, 0.96f), (1.25, 0.45, 0.86f), (2.0, 0.65, 0.94f), (3.0, 0.35, 0.86f), (3.5, 0.35, 0.90f) }, // Breath after kick 1
                                                    2 => new[] { (0.0, 0.85, 1.00f), (1.0, 0.40, 0.82f), (1.5, 0.85, 0.94f), (2.5, 0.60, 0.88f), (3.25, 0.55, 0.92f) }, // Big wide chops
                                                    _ => new[] { (0.0, 0.32, 0.96f), (0.5, 0.32, 0.84f), (1.5, 0.65, 0.95f), (2.5, 0.32, 0.88f), (3.0, 0.32, 0.84f), (3.5, 0.38, 0.94f) },
                                                };
                                    }
                                    bool strum = arr.Palette.CompStyle == "SyncStabs" && arr.Palette.PadType != "FMKeys";
                                    if (leadInPush > 0.01 && pattern[0].off > 0.01)
                                        CompHit(voicing, -leadInPush, leadInPush * 0.95, 0.94f, strum);
                                    foreach (var (off, dur, vel) in pattern)
                                        CompHit(voicing, off, dur, vel, strum, applySwing: true);
                                    break;
                                }
                            case "TresilloComp":
                                {
                                    // 3-3-2 chord placement: hits land on 1, & of 2 and & of 3 (the tresillo cell)
                                    (double off, double dur, float vel)[] pattern = compVar switch
                                    {
                                        0 => new[] { (0.0, 0.60, 1.00f), (1.5, 0.55, 0.88f), (2.5, 0.90, 0.92f) },
                                        1 => new[] { (0.0, 0.45, 0.96f), (0.75, 0.40, 0.80f), (1.5, 0.55, 0.90f), (2.5, 0.45, 0.86f), (3.25, 0.55, 0.92f) },
                                        2 => new[] { (0.5, 0.55, 0.94f), (2.0, 0.55, 0.88f), (3.0, 0.80, 0.92f) }, // delayed tresillo
                                        _ => new[] { (0.0, 1.30, 1.00f), (1.5, 0.50, 0.84f), (2.5, 0.50, 0.88f), (3.5, 0.40, 0.90f) },
                                    };
                                    if (leadInPush > 0.01 && pattern[0].off > 0.01)
                                        CompHit(voicing, -leadInPush, leadInPush * 0.9, 0.94f, strum: false);
                                    foreach (var (off, dur, vel) in pattern)
                                        CompHit(voicing, off, dur, vel, strum: false, applySwing: true);
                                    break;
                                }
                            case "HalfTimeComp":
                                {
                                    // Sparse half-time landings: chords hit on 1 and & of 3 (or the backbeat),
                                    // leaving long holes for the melody and drums to breathe
                                    (double off, double dur, float vel)[] pattern = compVar switch
                                    {
                                        0 => new[] { (0.0, 1.80, 1.00f), (2.5, 1.30, 0.90f) },
                                        1 => new[] { (0.0, 0.90, 0.98f), (2.5, 1.40, 0.92f) },
                                        2 => new[] { (1.0, 1.40, 0.96f), (3.0, 0.90, 0.88f) }, // backbeat landings
                                        _ => new[] { (0.0, 2.40, 1.00f), (3.5, 0.40, 0.86f) },  // long hold + late pickup
                                    };
                                    if (leadInPush > 0.01 && pattern[0].off > 0.01)
                                        CompHit(voicing, -leadInPush, leadInPush * 0.9, 0.94f, strum: false);
                                    foreach (var (off, dur, vel) in pattern)
                                        CompHit(voicing, off, dur, vel, strum: false, applySwing: true);
                                    break;
                                }
                            case "SidechainPad":
                                {
                                    var wide = new List<int>(voicing);
                                    if (energy >= 3 && voicing.Count > 0) wide.Add(voicing[0] + 12);

                                    if (compVar == 0 || lenBeats < 2.5)
                                    {
                                        CompHit(wide, 0.0, lenBeats * 0.96, 1.0f, strum: false);
                                    }
                                    else if (compVar == 1) // Split half-bar swells
                                    {
                                        CompHit(wide, 0.0, 1.90, 1.0f, strum: false);
                                        CompHit(wide, 2.0, lenBeats - 2.08, 0.92f, strum: false);
                                    }
                                    else if (compVar == 2 && leadInPush < 0.01) // Delayed beat-1.5 swell (leaves beat 1 open)
                                    {
                                        CompHit(wide, 0.5, lenBeats - 0.58, 0.96f, strum: false);
                                    }
                                    else // 3-3-2 breathing swells
                                    {
                                        CompHit(wide, 0.0, 1.42, 1.0f, strum: false);
                                        CompHit(wide, 1.5, 1.42, 0.92f, strum: false);
                                        CompHit(wide, 3.0, lenBeats - 3.08, 0.88f, strum: false);
                                    }
                                    break;
                                }
                            case "ChopComp":
                                {
                                    // Boom-bap sample chop: a held stab, a short re-trigger on the "a" of 2, and a
                                    // second phrase on the & of 3, as if an MPC were cutting a soul record
                                    (double off, double dur, float vel)[] pattern = compVar % 2 == 0
                                        ? new[] { (0.0, 1.55, 1.00f), (1.75, 0.45, 0.80f), (2.5, 1.35, 0.90f) }
                                        : new[] { (0.0, 0.85, 1.00f), (1.0, 0.40, 0.72f), (2.0, 1.20, 0.92f), (3.5, 0.40, 0.78f) };
                                    if (leadInPush > 0.01 && pattern[0].off > 0.01)
                                        CompHit(voicing, -leadInPush, leadInPush * 0.9, 0.94f, strum: false);
                                    foreach (var (off, dur, vel) in pattern)
                                        CompHit(voicing, off, dur, vel, strum: false, applySwing: true);
                                    break;
                                }
                            case "BossaComp":
                                {
                                    // Joao Gilberto-style batida: the thumb keeps the bass, the fingers pluck the
                                    // chord on the off-beats; alternate bars answer with the displaced figure
                                    bool answerBar = bar % 2 == 1;
                                    (double off, double dur, float vel)[] pattern = !answerBar
                                        ? new[] { (0.0, 0.42, 0.92f), (0.75, 0.40, 0.78f), (1.5, 0.45, 0.86f), (2.5, 0.42, 0.82f), (3.0, 0.40, 0.74f) }
                                        : new[] { (0.5, 0.42, 0.86f), (1.5, 0.40, 0.80f), (2.25, 0.45, 0.84f), (3.0, 0.42, 0.80f), (3.5, 0.40, 0.76f) };
                                    if (leadInPush > 0.01 && pattern[0].off > 0.01)
                                        CompHit(voicing, -leadInPush, leadInPush * 0.9, 0.90f, strum: false);
                                    foreach (var (off, dur, vel) in pattern)
                                        CompHit(voicing, off, dur, vel, strum: false);
                                    break;
                                }
                            case "BedroomStrum":
                                {
                                    // Lazy down-up 8th strums with the accent on 2 and 4 and a breath before bar end
                                    for (int e = 0; e < 8; e++)
                                    {
                                        if (e == 7 && !phraseEnd) continue;
                                        if (compVar % 2 == 1 && e is 1 or 5) continue;   // looser variant drops two upstrokes
                                        bool down = e % 2 == 0;
                                        float vel = (e is 2 or 6) ? 0.96f : down ? 0.84f : 0.66f;
                                        CompHit(voicing, e * 0.5, down ? 0.46 : 0.30, vel, strum: true, down: !down, applySwing: true);
                                    }
                                    break;
                                }
                            case "HighlifeComp":
                                {
                                    // Highlife / afrobeats guitar: interlocking single-note picking (root-3rd-5th-top)
                                    // on the 16th grid, leaving the downbeat to the kick
                                    var seq = new List<int>(voicing);
                                    if (seq.Count == 0) break;
                                    double[] offs = compVar % 2 == 0
                                        ? new[] { 0.5, 0.75, 1.25, 1.5, 2.5, 2.75, 3.25, 3.5 }
                                        : new[] { 0.25, 0.75, 1.0, 1.5, 2.25, 2.75, 3.0, 3.5 };
                                    for (int e = 0; e < offs.Length; e++)
                                    {
                                        double off = offs[e] + Sw((int)Math.Round(offs[e] * 4.0));
                                        if (off >= compLimit - 0.1) break;
                                        int note = seq[(e * 2 + (e / 4)) % seq.Count] + 12;
                                        float vel = e % 2 == 0 ? 0.82f : 0.66f;
                                        float pan = e % 2 == 0 ? 0.30f : -0.18f;
                                        RenderPadVoice(pL, pR, note, LocalSample(startBeat + off), (float)(spb * 0.30), compPad, pan, vel, localRng, activeWt, activeMs);
                                    }
                                    break;
                                }
                            case "AmbientSwell":
                                {
                                    // One long, soft chord per change and an occasional echo of its top note:
                                    // lots of air for the melody, nothing percussive
                                    CompHit(voicing, 0.0, lenBeats * 0.98, 0.78f, strum: false);
                                    if (lenBeats >= 3.99 && voicing.Count > 0 && compVar % 2 == 0 && 2.5 < compLimit - 0.1)
                                    {
                                        int top = voicing[^1] + 12;
                                        RenderPadVoice(pL, pR, top, LocalSample(startBeat + 2.5), (float)(spb * 1.2), compPad, 0.35f, 0.42f, localRng, activeWt, activeMs);
                                    }
                                    break;
                                }
                            default: // StrumHold
                                {
                                    if (compVar == 0 || lenBeats < 2.5)
                                    {
                                        CompHit(voicing, 0.0, lenBeats * 0.94, 1.0f, strum: true, down: isPickup);
                                    }
                                    else if (compVar == 1 && leadInPush < 0.01) // Enters on "& of 1"
                                    {
                                        CompHit(voicing, 0.5, lenBeats - 0.58, 0.95f, strum: true, down: false);
                                    }
                                    else if (compVar == 2) // Two-hit breath (1 and 3&)
                                    {
                                        CompHit(voicing, 0.0, 2.35, 1.0f, strum: true, down: false);
                                        CompHit(voicing, 2.5, lenBeats - 2.58, 0.82f, strum: true, down: true);
                                    }
                                    else if (leadInPush < 0.01) // Beat-2 entrance (kick + bass solo on beat 1)
                                    {
                                        CompHit(voicing, 1.0, lenBeats - 1.08, 0.94f, strum: true, down: false);
                                    }
                                    else
                                    {
                                        CompHit(voicing, 0.0, lenBeats * 0.94, 1.0f, strum: true, down: isPickup);
                                    }
                                    break;
                                }
                        }
                    }
                }

                // --- Extra pad layers (soft, sustained, on top of whatever the comp plays) ---
                if (layerPads.Count > 0 && voicing != null && pL != null && pR != null && !isPassingFill && lenBeats >= 1.5)
                {
                    float lDur = (float)((lenBeats + leadInPush) * spb * 0.97);
                    for (int li = 0; li < layerPads.Count; li++)
                    {
                        if (!LayerOn(bar, li)) continue;
                        var notes = li == 0 ? voicing.Where(m => m >= 52).ToList()
                                            : voicing.OrderByDescending(m => m).Take(2).Select(m => m + 12).Where(m => m <= 88).ToList();
                        if (li == 0 && notes.Count < 2) notes = voicing.ToList();
                        float baseVel = (li == 0 ? 0.58f : 0.40f) * (padLoose ? 0.8f : 1f);
                        for (int i = 0; i < notes.Count; i++)
                        {
                            float pan = notes.Count > 1 ? (li == 0 ? 0.55f : -0.55f) * (2f * i / (notes.Count - 1) - 1f) : 0f;
                            int st = Math.Max(0, LocalSample(startBeat - leadInPush) + (int)(localRng.NextDouble() * 0.012 * MixSampleRate));
                            RenderPadVoice(pL, pR, notes[i], st, lDur, layerPads[li], pan,
                                baseVel * (0.94f + (float)localRng.NextDouble() * 0.10f), localRng, activeWt, activeMs);
                        }
                    }
                }

                lock (mixLock)
                {
                    for (int k = 0; k < segLen; k++)
                    {
                        int dst = segStart + k;
                        bassL[dst] += bL[k];
                        bassR[dst] += bR[k];
                    }
                    if (pL != null && pR != null)
                    {
                        for (int k = 0; k < segLen; k++)
                        {
                            int dst = segStart + k;
                            padL[dst] += pL[k];
                            padR[dst] += pR[k];
                        }
                    }
                    if (aL != null && aR != null)
                    {
                        for (int k = 0; k < segLen; k++)
                        {
                            int dst = segStart + k;
                            arpL[dst] += aL[k];
                            arpR[dst] += aR[k];
                        }
                    }
                }
            });

            // 3b. Ending hit after the last bar (drills only)
            if (!loopMode)
            {
                int endIdx = BeatToSample(bars * 4.0);
                StampMonoSample(drumL, drumR, kick, endIdx, 0.9f, 0f);
                kickHits.Add(endIdx);
                StampMonoSample(drumL, drumR, crash, endIdx, 0.42f, 0.15f);
                StampMonoSample(snareVerbL, snareVerbR, crash, endIdx, 0.25f, 0.15f);
                if (edm) RenderImpact(fxL, fxR, endIdx, 0.28f, rng);

                var endCh = arr.ChordAtBar(bars);
                int endRoot = 36 + ((tonic + endCh.SemitoneOffset) % 12);
                if (endRoot > 45) endRoot -= 12;
                RenderSubNote(bassL, bassR, endRoot, endIdx, 1.4f, 0.5f);
                if (!arr.MuteBackingChords)
                    RenderChordHitInto(padL, padR, VoiceLeadChord(tonic, endCh, prevVoicing), bars * 4.0, 0, 1.6f, 0.9f, strum: false, strumDown: false, rng);
            }

            // 4. Sidechain envelope driven by the actual kick hits
            float[] pump = new float[totalSamples];
            {
                int att = (int)(0.004 * MixSampleRate);
                int rel = (int)(Math.Min(0.6, spb * 0.62) * MixSampleRate);
                foreach (int k0 in kickHits)
                {
                    for (int k = 0; k < rel; k++)
                    {
                        int n = k0 + k;
                        if (n < 0) continue;
                        if (n >= totalSamples) break;
                        float s = k < att ? k / (float)att : MathF.Pow(1f - (k - att) / (float)(rel - att), 2f);
                        if (s > pump[n]) pump[n] = s;
                    }
                }
            }

            // Sustained basses get their own short sidechain envelope, independent of BPM.
            bool fastBassSidechain = arr.Palette.BassType is "Reese" or "GritSustain" or "AggroReese";
            float[]? fastBassPump = fastBassSidechain ? new float[totalSamples] : null;
            if (fastBassPump != null)
            {
                int attack = Math.Max(1, (int)(0.004f * MixSampleRate));
                int hold = (int)(0.008f * MixSampleRate);
                int recovery = Math.Max(1, (int)(0.110f * MixSampleRate));
                int releaseStart = attack + hold;
                int end = releaseStart + recovery;

                foreach (int kickIndex in kickHits)
                {
                    for (int k = 0; k < end; k++)
                    {
                        int n = kickIndex + k;
                        if (n < 0) continue;
                        if (n >= totalSamples) break;

                        // Fast dip, brief room for the kick, then rapid recovery.
                        float s;
                        if (k < attack) s = k / (float)attack;
                        else if (k < releaseStart) s = 1f;
                        else
                        {
                            float remaining = 1f - (k - releaseStart) / (float)recovery;
                            s = remaining * remaining;
                        }
                        if (s > fastBassPump[n]) fastBassPump[n] = s;
                    }
                }
            }

            // 5. Pad/arp bus (skipped completely when backing chords are muted)
            if (!arr.MuteBackingChords)
            {
                // The counter-melody rides the pad bus so it gets the same pocket EQ, space and sidechain as the chords
                if (leadNotes.Count > 0)
                {
                    // Rendered straight onto the pad bus (gain folded into velocity) to avoid two more full-length buffers
                    var leadRng = new Random(arr.Seed ^ 0x1EAD);
                    float leadPan = (float)(leadRng.NextDouble() * 0.5 - 0.25);
                    float leadGain = leadType is "BellLead" or "PluckLead" or "GlassLead" ? 2.2f : 1.8f;
                    foreach (var (lb, ll, lm, lv) in leadNotes)
                    {
                        int si = BeatToSample(lb) + (int)((leadRng.NextDouble() * 2 - 1) * 0.004 * MixSampleRate);
                        RenderLeadVoice(padL, padR, lm, Math.Max(0, si), (float)(ll * spb), leadType, leadPan, lv * leadGain, leadRng);
                    }
                }
                if (keysFillNotes.Count > 0)
                {
                    // Same patch as the chords, a little softer than the comp, so the fills flow out of the part
                    var kfRng = new Random(arr.Seed ^ 0x6E76);
                    foreach (var (kb, kl, km, kv) in keysFillNotes)
                    {
                        int si = BeatToSample(kb) + (int)((kfRng.NextDouble() * 2 - 1) * 0.006 * MixSampleRate);
                        RenderPadVoice(padL, padR, km, Math.Max(0, si), (float)(kl * spb), compPad,
                                       (float)(kfRng.NextDouble() * 0.3 - 0.15), kv * 0.72f, kfRng, activeWt, activeMs);
                    }
                }
                if (arpEnabled)
                {
                    for (int n = 0; n < totalSamples; n++)
                    {
                        padL[n] += arpL[n] * 0.55f;
                        padR[n] += arpR[n] * 0.55f;
                    }
                }
                ApplyStereoHighPass(padL, padR, 180f);
                // Carve a pocket for the sight-reading melody (roughly 350 Hz - 2.5 kHz) and soften the top so the
                // chords sit behind the player instead of competing with them
                ApplyStereoEq(padL, padR,
                    Biquad.Peaking(1000, 0.6, edm ? -4.5 : -3.5),
                    Biquad.HighShelf(7000, -3.0));

                // Section-aware tone: groove sections sit darker, drops/choruses open up, with a smooth one-bar
                // glide. Acoustic tracks also swell gently into a new section instead of using the EDM high-pass sweep.
                ApplyTimeVaryingLowPass(padL, padR, n =>
                {
                    double beat = (n - leadSamples) / (double)MixSampleRate / spb;
                    if (beat < 0) return Energy(0) >= 3 ? 12000f : 3400f;
                    int bar = Math.Min(bars - 1, (int)(beat / 4.0));
                    double inBar = beat - bar * 4.0;
                    bool opening = bar + 1 < bars && Energy(bar + 1) > Energy(bar);
                    if (Energy(bar) >= 3) return 12000f;
                    return opening ? (float)(3400.0 * Math.Pow(12000.0 / 3400.0, inBar / 4.0)) : 3400f;
                }, (float)barSec * 0.25f);

                if (!edm)
                {
                    float swellGain = 1f;
                    float swellCoef = 1f - MathF.Exp(-1f / (0.08f * MixSampleRate));
                    for (int n = 0; n < totalSamples; n++)
                    {
                        double beat = (n - leadSamples) / (double)MixSampleRate / spb;
                        float target = 1f;
                        if (beat >= 0)
                        {
                            int bar = (int)(beat / 4.0);
                            double inBar = beat - bar * 4.0;
                            if (bar < bars && (FullBuild(bar) || HalfBuild(bar)) && inBar >= 2.0)
                                target = 1f + 0.22f * (float)((inBar - 2.0) / 2.0);
                        }
                        swellGain += swellCoef * (target - swellGain);
                        padL[n] *= swellGain; padR[n] *= swellGain;
                    }
                }

                if (edm) ApplyTimeVaryingHighPass(padL, padR, n =>
                {
                    double beat = (n - leadSamples) / (double)MixSampleRate / spb;
                    if (beat < 0) return 0f;
                    int bar = (int)(beat / 4.0);
                    if (bar >= bars) return 0f;
                    double inBar = beat - bar * 4.0;
                    if (FullBuild(bar)) return (float)(200.0 * Math.Pow(9.0, inBar / 4.0));
                    if (HalfBuild(bar) && inBar >= 2.0) return (float)(200.0 * Math.Pow(5.0, (inBar - 2.0) / 2.0));
                    return 0f;
                });

                ApplyStereoChorus(padL, padR, arr.Palette.ChorusMix);
                ApplyPingPongDelay(padL, padR, spb, arr.Bpm, arr.Palette.DelayMix + (arpEnabled ? 0.06f : 0f));

                for (int n = 0; n < totalSamples; n++)
                {
                    float m = 0.5f * (padL[n] + padR[n]);
                    float s = 0.5f * (padL[n] - padR[n]) * 1.3f;
                    padL[n] = m + s;
                    padR[n] = m - s;
                }
            }

            if (hasClapThrow && drumDelayL != null && drumDelayR != null)
            {
                ApplyStereoHighPass(drumDelayL, drumDelayR, 350f);
                ApplyPingPongDelay(drumDelayL, drumDelayR, spb, arr.Bpm, arr.Groove.ClapThrowDelay, wetOnly: true, delayBeatsOverride: 0.75);
                for (int n = 0; n < totalSamples; n++)
                {
                    fxL[n] += drumDelayL[n] * 0.85f;
                    fxR[n] += drumDelayR[n] * 0.85f;
                    snareVerbL[n] += drumDelayL[n] * 0.55f;
                    snareVerbR[n] += drumDelayR[n] * 0.55f;
                }
            }

            // 6. Reverb send: pads, snare/clap room and FX get a shared space
            // Long drills (48 bars at a slow tempo is ~10M samples per buffer) reuse buses that are finished with
            // instead of allocating new ones: the arp bus has already been summed into the pads at this point
            // (and is fully overwritten below), and the snare-verb bus is free once the reverb input is built
            float[] revInL = arpL, revInR = arpR;
            float[] revOutL = new float[totalSamples], revOutR = new float[totalSamples];
            float padVerbSend = arr.Palette.ReverbSend;
            float drumRoom = edm ? 0.03f : 0.06f;  // a little of the whole kit in the same space glues it to the band
            for (int n = 0; n < totalSamples; n++)
            {
                revInL[n] = padL[n] * padVerbSend + snareVerbL[n] * 0.22f + fxL[n] * 0.45f + drumL[n] * drumRoom;
                revInR[n] = padR[n] * padVerbSend + snareVerbR[n] * 0.22f + fxR[n] * 0.45f + drumR[n] * drumRoom;
            }
            // Bigger send = longer, lusher tail; damping keeps the tail warm rather than splashy
            RenderPlateReverb(revInL, revInR, revOutL, revOutR, rt60: 1.2f + 2.4f * padVerbSend, damping: 0.42f);
            ApplyStereoHighPass(revOutL, revOutR, 240f);
            ApplyStereoEq(revOutL, revOutR, Biquad.Peaking(1200, 0.7, -2.0), Biquad.LowPass(6500));

            // Bass bus: a small dip where the melody lives, no fizz above ~5-6 kHz on acoustic tracks,
            // and the stereo image narrowed so the low end stays centred
            ApplyStereoEq(bassL, bassR, edm
                ? new[] { Biquad.Peaking(1150, 0.8, -2.5) }
                : new[] { Biquad.Peaking(1150, 0.8, -2.5), Biquad.LowPass(5200) });
            for (int n = 0; n < totalSamples; n++)
            {
                float m = 0.5f * (bassL[n] + bassR[n]), sd = 0.5f * (bassL[n] - bassR[n]) * 0.7f;
                bassL[n] = m + sd; bassR[n] = m - sd;
            }

            // 7. Drum bus glue (parallel compression + soft saturation), then mixdown with sidechain ducking
            ApplyDrumBus(drumL, drumR, edm ? 1.15f : 1.0f);
            ApplyStereoEq(drumL, drumR, Biquad.HighShelf(10000, -1.5));
            float[] masterL = snareVerbL, masterR = snareVerbR;   // fully overwritten below
            // Heavy pumping is an EDM effect: acoustic / mallet / orchestral / choir palettes only breathe slightly
            float scDepth = edm ? arr.Palette.SidechainDepth : Math.Min(arr.Palette.SidechainDepth, 0.12f);
            float bassDepth = edm ? Math.Min(0.85f, scDepth + 0.25f) : scDepth * 0.5f;
            // A noticeable dip, but only for the short dedicated bass envelope.
            if (fastBassSidechain) bassDepth = 0.65f;

            for (int n = 0; n < totalSamples; n++)
            {
                float p = pump[n];
                float padDuck = 1f - scDepth * p;
                float bassP = fastBassPump != null ? fastBassPump[n] : p;
                float bassDuck = (1f - bassDepth * bassP) * bassGate[n];
                float revDuck = 1f - scDepth * 0.5f * p;

                masterL[n] = drumL[n] * 0.70f + bassL[n] * 0.52f * bassDuck + padL[n] * 0.40f * padDuck
                           + revOutL[n] * 0.34f * revDuck + fxL[n] * 0.45f;
                masterR[n] = drumR[n] * 0.70f + bassR[n] * 0.52f * bassDuck + padR[n] * 0.40f * padDuck
                           + revOutR[n] * 0.34f * revDuck + fxR[n] * 0.45f;
            }

            // 8. Seamless loops: fold the tail back onto the start so reverb/delay carry across the loop point
            int outSamples = totalSamples;
            if (loopMode)
            {
                for (int n = loopSamples; n < totalSamples; n++)
                {
                    int dst = (n - loopSamples) % loopSamples;
                    masterL[dst] += masterL[n];
                    masterR[dst] += masterR[n];
                }
                outSamples = loopSamples;
            }

            // Ambient beds are sparse (no kick/hat drive), so lift them toward the other genres' loudness
            // instead of leaving a ~7 dB volume drop between drills
            if (gStyle == "ambient_cinematic")
                for (int n = 0; n < outSamples; n++) { masterL[n] *= 1.6f; masterR[n] *= 1.6f; }
            ApplyMasteringChain(masterL, masterR, outSamples);
            string? written = WritePracticeWav(fileName, masterL, masterR, outSamples);
            // A long slow drill holds ~1 GB of mix buses; hand it back right away instead of waiting for the
            // low-latency GC mode to get round to the large-object heap
            if (totalSamples > 4 * 1024 * 1024)
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            }
            return written;
        }

        static string? WritePracticeWav(string fileName, float[] l, float[] r, int count)
        {
            byte[] wav = new byte[44 + count * 4];
            using (var ms = new MemoryStream(wav))
            using (var bw = new BinaryWriter(ms, Encoding.ASCII))
            {
                bw.Write("RIFF".ToCharArray());
                bw.Write(36 + count * 4);
                bw.Write("WAVE".ToCharArray());
                bw.Write("fmt ".ToCharArray());
                bw.Write(16);
                bw.Write((short)1);                  // PCM
                bw.Write((short)2);                  // Stereo
                bw.Write(MixSampleRate);
                bw.Write(MixSampleRate * 4);         // Byte rate
                bw.Write((short)4);                  // Block align
                bw.Write((short)16);                 // 16-bit
                bw.Write("data".ToCharArray());
                bw.Write(count * 4);

                // TPDF dither keeps quiet reverb tails smooth at 16-bit
                var dither = new Random(1);
                for (int n = 0; n < count; n++)
                {
                    float d = (float)(dither.NextDouble() - dither.NextDouble());
                    bw.Write((short)Math.Clamp(MathF.Round(l[n] * 32767f + d), -32767f, 32767f));
                    bw.Write((short)Math.Clamp(MathF.Round(r[n] * 32767f + d), -32767f, 32767f));
                }
            }

            try
            {
                string outPath = SavePath(fileName);
                File.WriteAllBytes(outPath, wav);
                return outPath;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[PracticeAudio] Failed to write backing track: " + ex.Message);
                return null;
            }
        }

        /// <summary>High-pass whose cutoff follows an automation curve (0 = bypass). Used for build sweeps.</summary>
        static void ApplyTimeVaryingHighPass(float[] bufL, float[] bufR, Func<int, float> cutoffAt)
        {
            var fL = new SvfFilter(); var fR = new SvfFilter();
            float cur = 0f;
            for (int n = 0; n < bufL.Length; n++)
            {
                if ((n & 63) == 0)
                {
                    cur = cutoffAt(n);
                    if (cur > 20f) { fL.Set(cur, 0.9f); fR.Set(cur, 0.9f); }
                }
                float hl = fL.ProcessHigh(bufL[n]);
                float hr = fR.ProcessHigh(bufR[n]);
                if (cur > 20f) { bufL[n] = hl; bufR[n] = hr; }
            }
        }

        /// <summary>Clean mono sub sine (kept below ~80 Hz) under the characterful bass patches.</summary>
        static void RenderSubNote(float[] mixL, float[] mixR, int midi, int startIdx, float durationSec, float gain)
        {
            float f = MidiToFreq(midi);
            while (f > 82f) f *= 0.5f;
            float du = f / MixSampleRate, u = 0f;
            int count = (int)((durationSec + 0.06f) * MixSampleRate);
            var adsr = new FastAdsr(durationSec, 0.006f, 0.2f, 0.9f, 0.05f);

            for (int k = 0; k < count; k++)
            {
                int idx = startIdx + k;
                if (idx >= mixL.Length) break;
                float env = adsr.Next(k);
                u += du; if (u >= 1f) u -= 1f;
                if (idx < 0) continue;
                float s = MathF.Tanh(MathF.Sin(MathF.Tau * u) * 1.3f) * env * gain;
                mixL[idx] += s;
                mixR[idx] += s;
            }
        }

        // =====================================================================
        //  Resonant SVF Bass Voices
        // =====================================================================
        // Keep fixed phase offsets and exact harmonics tied to a single oscillator.
        static float WrapBassPhase(float phase) => phase - MathF.Floor(phase);

        static float BassRelease(string bassType) =>
              bassType is "Reese" or "AggroReese" or "GritSustain" ? 0.060f
            : bassType is "LiquidWub" or "DeepWobble" or "PulseWub" or "GrowlWub" or "WonkBass" or "DonkFM" ? 0.065f
            : 0.10f;

        [ThreadStatic] static float[]? bassScratchL;
        [ThreadStatic] static float[]? bassScratchR;

        /// <summary>Renders a bass note via scratch buffers and mixes it in with a 10 ms end fade (no release clicks).</summary>
        static void RenderBassNote(float[] mixL, float[] mixR, int midi, int startIdx, float durationSec, string bassType, Random rng, double spb = 0.5, float vel = 1f, int? anchorMidi = null)
        {
            int count = (int)((durationSec + BassRelease(bassType)) * MixSampleRate);
            int n = Math.Min(count, mixL.Length - startIdx);
            if (n <= 0 || count <= 0) return;
            if (bassScratchL == null || bassScratchL.Length < count)
            {
                int cap = Math.Max(count, 1 << 16);
                bassScratchL = new float[cap];
                bassScratchR = new float[cap];
            }
            var sL = bassScratchL; var sR = bassScratchR!;
            Array.Clear(sL, 0, count);
            Array.Clear(sR, 0, count);
            RenderBassNoteCore(sL, sR, midi, 0, durationSec, bassType, rng, spb, vel, anchorMidi);
            int fade = Math.Min(441, n);
            int fadeFrom = n - fade;
            for (int k = Math.Max(0, -startIdx); k < n; k++)
            {
                float gk = k >= fadeFrom ? (n - k) / (float)fade : 1f;
                mixL[startIdx + k] += sL[k] * gk;
                mixR[startIdx + k] += sR[k] * gk;
            }
        }

        static void RenderBassNoteCore(float[] mixL, float[] mixR, int midi, int startIdx, float durationSec, string bassType, Random rng, double spb , float vel , int? anchorMidi )
        {
            // Fold the root first, then restore the interval so octave accents survive.
            int interval = 0;
            if (anchorMidi.HasValue && (bassType is "Reese" or "AggroReese" or "GritSustain"))
            {
                interval = midi - anchorMidi.Value;
                midi = anchorMidi.Value;
            }
            midi += bassType switch
            {
                "Reese" or "LiquidWub" or "DeepWobble" or "PulseWub" or "GrowlWub" => -12,
                "TriSub" or "WarmSub" or "PluckSaw" or "OctSaw" or "RollingBass"   => -12,
                "Acid303" or "FunkFM" or "LogDrum" or "HouseBass"                  => -12,
                "GritSustain" or "AggroReese"                                      => -12,
                "bh_wonk" or "bh_donk"    => -24,
                _ => 0 // Keep AcousticBass at its current octave (or add it above)
            };
            // Keep sub fundamentals above ~41 Hz (E1) so low keys like C/D don't disappear on headphones/laptops
            while (midi < 28) midi += 12;
            midi += interval;
            // Allow six decay time constants before truncating gated bass tails.
            float release = BassRelease(bassType);
            int count = (int)((durationSec + release) * MixSampleRate);
            float f0 = MidiToFreq(midi);
            float du0 = f0 / MixSampleRate;

            if (bassType == "HouseBass")
            {
                // Bass house growl: FM body an octave up with a pitch "dip" on the attack, a snappy
                // resonant filter envelope and a clean sub underneath. Drive gives it the talking bite.
                float duTop = MidiToFreq(midi + 12) / MixSampleRate;
                float duSaw = MidiToFreq(midi + 12, 9f) / MixSampleRate;
                float u1 = 0f, u2 = 0.31f, us = 0f;
                var f1 = new SvfFilter(); var f2 = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.003f, 0.11f, 0.55f, 0.05f);
                float dcOff = MathF.Tanh(0.12f);
                float dipCurDu = duTop, dipCurDuS = duSaw;
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    float t = k / (float)MixSampleRate;
                    if ((k & 15) == 0)
                    {
                        float fc = 260f + 2300f * MathF.Exp(-t / 0.060f);
                        f1.Set(fc, 2.6f); f2.Set(fc * 1.08f, 2.6f);
                        float dip = MathF.Pow(2f, 4f * MathF.Exp(-t / 0.018f) / 12f);   // +4 st falling into pitch
                        dipCurDu = duTop * dip; dipCurDuS = duSaw * dip;
                    }
                    float idxFm = 0.9f + 3.2f * MathF.Exp(-t / 0.08f);
                    float fm = MathF.Sin(MathF.Tau * u1 + idxFm * MathF.Sin(MathF.Tau * u1 * 1.0f));
                    float saw = SawBlep(u2, dipCurDuS);
                    float sub = MathF.Sin(MathF.Tau * us) * 0.55f;
                    float gL = (MathF.Tanh(f1.ProcessLow(fm * 0.6f + saw * 0.45f) * 2.4f + 0.12f) - dcOff) * 0.55f;
                    float gR = (MathF.Tanh(f2.ProcessLow(fm * 0.45f + saw * 0.6f) * 2.4f + 0.12f) - dcOff) * 0.55f;
                    if (idx >= 0)
                    {
                        mixL[idx] += (gL + sub) * env * 0.58f * vel;
                        mixR[idx] += (gR + sub) * env * 0.58f * vel;
                    }
                    u1 += dipCurDu; if (u1 >= 1f) u1 -= 1f;
                    u2 += dipCurDuS; if (u2 >= 1f) u2 -= 1f;
                    us += du0; if (us >= 1f) us -= 1f;
                }
                return;
            }

            if (bassType == "RollingBass")
            {
                // Prog rolling bass: saw + narrow pulse through a quick filter envelope, sub sine for weight
                float duA = MidiToFreq(midi, -5f) / MixSampleRate, duB = MidiToFreq(midi, 5f) / MixSampleRate;
                float ua = 0f, ub = 0.5f, us = 0f;
                var f = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.002f, 0.09f, 0.35f, 0.04f);
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    if ((k & 15) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        f.Set(190f + (900f + 900f * vel) * MathF.Exp(-t / 0.045f), 1.7f);
                    }
                    float osc = SawBlep(ua, duA) * 0.55f + PulseBlep(ub, duB, 0.30f) * 0.30f;
                    float sub = MathF.Sin(MathF.Tau * us) * 0.50f;
                    if (idx >= 0)
                    {
                        float s = MathF.Tanh((f.ProcessLow(osc) + sub) * 1.3f) * env * 0.60f * vel;
                        mixL[idx] += s;
                        mixR[idx] += s;
                    }
                    ua += duA; if (ua >= 1f) ua -= 1f;
                    ub += duB; if (ub >= 1f) ub -= 1f;
                    us += du0; if (us >= 1f) us -= 1f;
                }
                return;
            }

            if (bassType == "Reese")
            {
                // Phase-locked saw layers retain a wide, dark tone without detune beating.
                float reesePhase = 0f;
                var adsr = new FastAdsr(durationSec, 0.012f, 0.20f, 0.92f, release / 6f);
                var svfL = new SvfFilter(); svfL.Set(580f, 2.0f);
                var svfR = new SvfFilter(); svfR.Set(603f, 2.0f);

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    float s0 = SawBlep(WrapBassPhase(reesePhase + 0.57f), du0);
                    float s1 = SawBlep(WrapBassPhase(reesePhase + 0.50f), du0);
                    float s2 = SawBlep(WrapBassPhase(reesePhase + 0.43f), du0);
                    float sub = MathF.Sin(MathF.Tau * reesePhase) * 0.48f;

                    float topL = svfL.ProcessLow((s0 * 0.7f + s1 * 0.5f + s2 * 0.3f) * 0.55f);
                    float topR = svfR.ProcessLow((s0 * 0.3f + s1 * 0.5f + s2 * 0.7f) * 0.55f);

                    if (idx >= 0)
                    {
                        mixL[idx] += (MathF.Tanh((topL + sub) * 1.25f) * env * 0.52f) * vel;
                        mixR[idx] += (MathF.Tanh((topR + sub) * 1.25f) * env * 0.52f) * vel;
                    }

                    reesePhase += du0; if (reesePhase >= 1f) reesePhase -= 1f;
                }
                return;
            }
            if (bassType == "GritSustain")
            {
                // Gritty Bass House sustain: phase-locked FM and saw, saturation and clean mono sub.
                float subF = f0;
                float topF = subF * 2f;

                float duSub = subF / MixSampleRate;
                float duTop = topF / MixSampleRate;
                float uSub = 0f;

                var lpL = new SvfFilter(); var lpR = new SvfFilter();
                var bpMidL = new SvfFilter(); bpMidL.Set(1075f, 2.4f);
                var bpMidR = new SvfFilter(); bpMidR.Set(1075f, 2.4f);
                var adsr = new FastAdsr(durationSec, 0.008f, 0.22f, 0.94f, release / 6f);
                float dcOff = MathF.Tanh(0.22f);
                float modIdx = 2.6f;

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        // A short attack sweep, then a fixed tone for the held note.
                        float fc = 780f + 450f * MathF.Exp(-t / 0.14f);
                        lpL.Set(fc, 2.2f);
                        lpR.Set(fc * 1.07f, 2.2f);
                        modIdx = 2.25f + 0.65f * MathF.Exp(-t / 0.18f);
                    }

                    // 2:3 FM from the shared sub phase: no drifting pitch or modulator wrap discontinuity.
                    float fm = MathF.Sin(MathF.Tau * 2f * uSub
                        + modIdx * MathF.Sin(MathF.Tau * 3f * uSub));
                    float saw = SawBlep(WrapBassPhase(2f * uSub + 0.29f), duTop);
                    float rawL = fm * 0.62f + saw * 0.45f;
                    float rawR = fm * 0.45f + saw * 0.62f;

                    // Resonant mid-snarl + asymmetric soft-clip + subtle foldover bite
                    float fL = lpL.ProcessLow(rawL) + bpMidL.ProcessBand(rawL) * 0.35f;
                    float fR = lpR.ProcessLow(rawR) + bpMidR.ProcessBand(rawR) * 0.35f;
                    float gritL = (MathF.Tanh(fL * 2.8f + 0.22f) - dcOff) + 0.14f * MathF.Sin(fL * 4.5f);
                    float gritR = (MathF.Tanh(fR * 2.8f + 0.22f) - dcOff) + 0.14f * MathF.Sin(fR * 4.5f);

                    float sub = MathF.Sin(MathF.Tau * uSub) * 0.58f;

                    if (idx >= 0)
                    {
                        mixL[idx] += MathF.Tanh((gritL * 0.56f + sub) * 1.25f) * env * 0.58f * vel;
                        mixR[idx] += MathF.Tanh((gritR * 0.56f + sub) * 1.25f) * env * 0.58f * vel;
                    }

                    uSub += duSub; if (uSub >= 1f) uSub -= 1f;
                }
                return;
            }

            if (bassType == "WonkBass")
            {
                // Bouncy bass-house wonk: rubbery pitch-scoop FM + vocal bandpass formant sweep + mono sub
                float subF = f0;
                while (subF > 82f) subF *= 0.5f;
                while (subF < 41f) subF *= 2f;
                float topF = subF * 2f;

                // Alternate upward scoop and downward pitch drop so consecutive hits sound playful
                bool scoopUp = rng.NextDouble() < 0.60;
                float bendSemis = scoopUp ? -7.0f : +9.0f;
                float bendTau = scoopUp ? 0.048f : 0.032f;

                float duSub = subF / MixSampleRate;
                float duTopBase = topF / MixSampleRate;
                float curDuTop = duTopBase;
                float uSub = 0f, uTop = 0f, uSaw = 0.25f;

                var bpL = new SvfFilter(); var bpR = new SvfFilter();
                var lp = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.005f, 0.14f, 0.45f, release);
                float fmIdx = 3.2f;

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    if ((k & 15) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float pitchEnv = MathF.Exp(-t / bendTau);
                        curDuTop = duTopBase * MathF.Pow(2f, (bendSemis * pitchEnv) / 12f);

                        // Peak opens slightly after the attack for that hollow "bwoing/wonk" articulation
                        float wonkCurve = MathF.Sin(Math.Clamp(t / Math.Max(0.08f, durationSec), 0f, 1f) * MathF.PI);
                        float bpHz = 280f + 1350f * wonkCurve + 420f * pitchEnv;
                        bpL.Set(bpHz, 3.1f);
                        bpR.Set(bpHz * 1.10f, 3.1f);
                        lp.Set(340f + 1800f * MathF.Exp(-t / 0.09f), 1.9f);
                        fmIdx = 1.1f + 3.4f * wonkCurve;
                    }

                    float fm = MathF.Sin(MathF.Tau * uTop + fmIdx * MathF.Sin(MathF.Tau * 2f * uTop));
                    float saw = PulseBlep(uSaw, curDuTop * 1.004f, 0.35f) * 0.38f;
                    float src = fm * 0.72f + saw;

                    float body = lp.ProcessLow(src) * 0.48f;
                    float wL = MathF.Tanh((body + bpL.ProcessBand(src) * 1.05f) * 2.0f) * 0.56f;
                    float wR = MathF.Tanh((body + bpR.ProcessBand(src) * 1.05f) * 2.0f) * 0.56f;
                    float sub = MathF.Sin(MathF.Tau * uSub) * 0.56f;

                    if (idx >= 0)
                    {
                        mixL[idx] += (wL + sub) * env * 0.60f * vel;
                        mixR[idx] += (wR + sub) * env * 0.60f * vel;
                    }

                    uSub += duSub; if (uSub >= 1f) uSub -= 1f;
                    uTop += curDuTop; if (uTop >= 1f) uTop -= 1f;
                    uSaw += curDuTop * 1.004f; if (uSaw >= 1f) uSaw -= 1f;
                }
                return;
            }

            if (bassType == "AggroReese")
            {
                // Aggressive Reese: five phase-locked saws and octave grit, with a stable split-band drive.
                float subF = f0;

                float duSub = subF / MixSampleRate;
                float duOct = duSub * 2f;
                float uSub = 0f;

                var hpL = new SvfFilter(); hpL.Set(115f, 0.707f);
                var hpR = new SvfFilter(); hpR.Set(115f, 0.707f);
                var lpL = new SvfFilter(); var lpR = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.014f, 0.18f, 0.94f, release / 6f);
                float dcOff = MathF.Tanh(0.24f);

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        // Retain only the attack transient; no repeating cutoff modulation.
                        float fc = 1185f + 450f * MathF.Exp(-t / 0.12f);
                        lpL.Set(fc, 2.75f);
                        lpR.Set(fc * 1.12f, 2.75f);
                    }

                    float s0 = SawBlep(WrapBassPhase(uSub + 0.84f), duSub);
                    float s1 = SawBlep(WrapBassPhase(uSub + 0.92f), duSub);
                    float s2 = SawBlep(uSub, duSub);
                    float s3 = SawBlep(WrapBassPhase(uSub + 0.08f), duSub);
                    float s4 = SawBlep(WrapBassPhase(uSub + 0.16f), duSub);
                    float oct = SawBlep(WrapBassPhase(2f * uSub + 0.13f), duOct) * 0.34f;

                    float rawL = (s0 * 0.85f + s1 * 0.70f + s2 * 0.55f + s3 * 0.30f + s4 * 0.15f) * 0.42f + oct;
                    float rawR = (s0 * 0.15f + s1 * 0.30f + s2 * 0.55f + s3 * 0.70f + s4 * 0.85f) * 0.42f + oct;

                    // Keep distortion above 115 Hz so the pure mono sub stays rock solid
                    float topL = MathF.Tanh(lpL.ProcessLow(hpL.ProcessHigh(rawL)) * 3.1f + 0.24f) - dcOff;
                    float topR = MathF.Tanh(lpR.ProcessLow(hpR.ProcessHigh(rawR)) * 3.1f + 0.24f) - dcOff;
                    float sub = MathF.Sin(MathF.Tau * uSub) * 0.56f;

                    if (idx >= 0)
                    {
                        mixL[idx] += MathF.Tanh((topL * 0.58f + sub) * 1.25f) * env * 0.56f * vel;
                        mixR[idx] += MathF.Tanh((topR * 0.58f + sub) * 1.25f) * env * 0.56f * vel;
                    }

                    uSub += duSub; if (uSub >= 1f) uSub -= 1f;
                }
                return;
            }

            if (bassType == "DonkFM")
            {
                // Hollow UK bassline FM donk: snappy 1:3 metallic knock + tight resonant LP + punchy sub
                float subF = f0;
                while (subF > 82f) subF *= 0.5f;
                while (subF < 41f) subF *= 2f;
                float topF = subF * 2f;

                float duSub = subF / MixSampleRate;
                float duTop = topF / MixSampleRate;
                float uSub = 0f, uTop = 0f;
                float fmIdx = 4.6f, fmDec = MathF.Exp(-1f / (0.042f * MixSampleRate));

                var donkSvf = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.002f, 0.13f, 0.28f, release);

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    if ((k & 15) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        donkSvf.Set(320f + 2400f * MathF.Exp(-t / 0.055f), 2.1f);
                    }

                    float donk = MathF.Sin(MathF.Tau * uTop + fmIdx * MathF.Sin(MathF.Tau * 3f * uTop));
                    fmIdx *= fmDec;
                    float sub = MathF.Sin(MathF.Tau * uSub) * 0.55f;

                    if (idx >= 0)
                    {
                        float s = MathF.Tanh((donkSvf.ProcessLow(donk) * 0.72f + sub) * 1.45f) * env * 0.62f * vel;
                        mixL[idx] += s;
                        mixR[idx] += s;
                    }

                    uSub += duSub; if (uSub >= 1f) uSub -= 1f;
                    uTop += duTop; if (uTop >= 1f) uTop -= 1f;
                }
                return;
            }
            if (bassType is "LiquidWub" or "DeepWobble" or "PulseWub" or "GrowlWub")
            {
                // One complete wub swell per crotchet (beat), starting closed on the beat and blooming into the off-beat
                float beatDur = Math.Max(0.12f, (float)spb);
                float detune = bassType == "GrowlWub" ? 11f : 7f;
                float duA = MidiToFreq(midi, -detune) / MixSampleRate;
                float duB = MidiToFreq(midi, +detune) / MixSampleRate;
                float phA = 0.0f, phB = 0.37f, subU = 0.0f;

                var wubSvfL = new SvfFilter();
                var wubSvfR = new SvfFilter();
                var wubAdsr = new FastAdsr(durationSec, 0.012f, 0.14f, 0.88f, release);
                float wubLfo = 0f;
                float dcOff = MathF.Tanh(0.16f);

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = wubAdsr.Next(k);

                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float phase = Math.Clamp(t / beatDur, 0f, 1f);

                        // GrowlWub peaks earlier for an aggressive "YOY/WAH" bite; others bloom smoothly mid-beat
                        float shapedPhase = bassType == "GrowlWub" ? MathF.Pow(phase, 0.72f) : phase;
                        wubLfo = 0.5f - 0.5f * MathF.Cos(MathF.Tau * shapedPhase);
                        if (bassType == "PulseWub") wubLfo = MathF.Pow(wubLfo, 1.55f);

                        float fc = bassType switch
                        {
                            "DeepWobble" => 115f + 460f * wubLfo,
                            "PulseWub"   => 150f + 920f * wubLfo,
                            "GrowlWub"   => 170f + 2280f * wubLfo,
                            _            => 140f + 720f * wubLfo  // LiquidWub
                        };
                        float q = bassType switch
                        {
                            "DeepWobble" => 1.70f,
                            "PulseWub"   => 2.35f,
                            "GrowlWub"   => 3.30f,
                            _            => 2.10f
                        };
                        wubSvfL.Set(fc, q);
                        wubSvfR.Set(fc * (bassType == "GrowlWub" ? 1.06f : 1.035f), q);
                    }

                    float sub = MathF.Sin(MathF.Tau * subU) * (bassType == "GrowlWub" ? 0.48f : 0.52f);
                    float topInL, topInR;

                    if (bassType == "GrowlWub")
                    {
                        // Metallic 1:3 FM growl + detuned saw grit, pushed into asymmetric diode saturation
                        float fmIdx = 1.3f + 2.9f * wubLfo;
                        float growl = MathF.Sin(MathF.Tau * phA + fmIdx * MathF.Sin(MathF.Tau * 3f * phA));
                        float grit = SawBlep(phB, duB);
                        topInL = growl * 0.65f + grit * 0.45f;
                        topInR = growl * 0.45f + grit * 0.65f;

                        float fL = MathF.Tanh(wubSvfL.ProcessLow(topInL) * 2.1f + 0.16f) - dcOff;
                        float fR = MathF.Tanh(wubSvfR.ProcessLow(topInR) * 2.1f + 0.16f) - dcOff;

                        if (idx >= 0)
                        {
                            mixL[idx] += (MathF.Tanh((fL * 0.72f + sub) * 1.25f) * env * 0.58f) * vel;
                            mixR[idx] += (MathF.Tanh((fR * 0.72f + sub) * 1.25f) * env * 0.58f) * vel;
                        }

                        phA += duA; if (phA >= 1f) phA -= 1f;
                        phB += duB; if (phB >= 1f) phB -= 1f;
                        subU += du0; if (subU >= 1f) subU -= 1f;
                        continue;
                    }
                    else if (bassType == "DeepWobble")
                    {
                        float fm = MathF.Sin(MathF.Tau * phA + 0.65f * MathF.Sin(MathF.Tau * 2f * phA));
                        float tri = 4f * MathF.Abs(phB - 0.5f) - 1f;
                        topInL = fm * 0.55f + tri * 0.35f;
                        topInR = fm * 0.45f + tri * 0.45f;
                    }
                    else if (bassType == "PulseWub")
                    {
                        float pA = PulseBlep(phA, duA, 0.35f);
                        float sB = SawBlep(phB, duB);
                        topInL = pA * 0.55f + sB * 0.35f;
                        topInR = pA * 0.35f + sB * 0.55f;
                    }
                    else // LiquidWub
                    {
                        float sA = SawBlep(phA, duA);
                        float sB = SawBlep(phB, duB);
                        float tri = 4f * MathF.Abs(subU - 0.5f) - 1f;
                        topInL = sA * 0.50f + sB * 0.25f + tri * 0.25f;
                        topInR = sA * 0.25f + sB * 0.50f + tri * 0.25f;
                    }

                    float outL = wubSvfL.ProcessLow(topInL) * 0.68f + sub;
                    float outR = wubSvfR.ProcessLow(topInR) * 0.68f + sub;

                    if (idx >= 0)
                    {
                        mixL[idx] += (MathF.Tanh(outL * 1.15f) * env * 0.52f) * vel;
                        mixR[idx] += (MathF.Tanh(outR * 1.15f) * env * 0.52f) * vel;
                    }

                    phA += duA; if (phA >= 1f) phA -= 1f;
                    phB += duB; if (phB >= 1f) phB -= 1f;
                    subU += du0; if (subU >= 1f) subU -= 1f;
                }
                return;
            }

            if (bassType == "LogDrum")
            {
                // Classic DX10-style Amapiano log drum: fast woody pitch drop + decaying 2-op FM knock + warm sub body
                float logU = 0f;
                float pitchDrop = 1.75f; // Starts ~2.75x fundamental for the hollow wooden attack
                float pitchDec = MathF.Exp(-1f / (0.011f * MixSampleRate));
                float logFm = 3.2f;
                float logFmDec = MathF.Exp(-1f / (0.026f * MixSampleRate));

                var logSvf = new SvfFilter();
                var logAdsr = new FastAdsr(durationSec, 0.002f, 0.19f, 0.20f, 0.09f);

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = logAdsr.Next(k);

                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        logSvf.Set(340f + 1350f * MathF.Exp(-t / 0.045f), 1.35f);
                    }

                    float curDu = du0 * (1f + pitchDrop);
                    pitchDrop *= pitchDec;

                    float body = MathF.Sin(MathF.Tau * logU + logFm * MathF.Sin(MathF.Tau * 2f * logU));
                    logFm *= logFmDec;

                    if (idx >= 0)
                    {
                        float filt = logSvf.ProcessLow(body);
                        float s = MathF.Tanh(filt * 1.55f) * env * 0.72f * vel;
                        mixL[idx] += s;
                        mixR[idx] += s;
                    }

                    logU += curDu;
                    if (logU >= 1f) logU -= 1f;
                }
                return;
            }

            if (bassType == "AcousticBass")
            {
                float period = MixSampleRate / f0;
                int bufLen = (int)MathF.Ceiling(period) + 4;
                float[] ring = new float[bufLen];

                float mean = 0f, excLp = 0f;
                for (int i = 0; i < bufLen; i++)
                {
                    float w = (float)(rng.NextDouble() * 2.0 - 1.0);
                    excLp += 0.14f * (w - excLp);
                    ring[i] = excLp + 0.35f * MathF.Sin(MathF.Tau * i / period);
                    mean += ring[i];
                }
                mean /= bufLen;
                for (int i = 0; i < bufLen; i++) ring[i] -= mean;

                float rho = MathF.Pow(0.001f, 1f / Math.Max(1f, f0 * 1.9f));
                int wr = 0;
                float lp = 0f;
                var cab = new SvfFilter(); cab.Set(680f, 0.8f);
                int noteSamples = (int)(durationSec * MixSampleRate);
                float relEnv = 1f, relCoef = MathF.Exp(-1f / (0.08f * MixSampleRate));

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;

                    float rPos = wr - period;
                    if (rPos < 0f) rPos += bufLen;
                    int i0 = (int)rPos % bufLen;
                    int i1 = (i0 + 1) % bufLen;
                    float frac = rPos - (int)rPos;
                    float delayed = ring[i0] * (1f - frac) + ring[i1] * frac;

                    lp += 0.36f * (delayed - lp);
                    ring[wr] = lp * rho;
                    wr = (wr + 1 == bufLen) ? 0 : wr + 1;

                    if (k >= noteSamples) relEnv *= relCoef;
                    if (idx >= 0)
                    {
                        float s = MathF.Tanh(cab.ProcessLow(delayed) * 1.6f) * relEnv * 0.72f;
                        mixL[idx] += (s) * vel;
                        mixR[idx] += (s) * vel;
                    }
                }
                return;
            }

            if (bassType == "FingerBass")
            {
                // Round fingerstyle electric bass: sine body with a triangle edge, a short finger
                // noise transient and a per-note lowpass that opens with velocity.
                // Played an octave lower than the other bass models (where a real 4-string sits); the triangle
                // edge is a touch stronger so the line still reads on small speakers
                float fDu = f0 * 0.5f >= 41.0f ? du0 * 0.5f : du0;   // never below a 4-string's low E (41 Hz)
                float u1 = 0f, u2 = 0f;
                float triDu = fDu;
                var body = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.004f, 0.30f, 0.42f, 0.06f);
                float fingerEnv = 0.5f + vel * 0.3f, fingerDec = MathF.Exp(-1f / (0.012f * MixSampleRate));
                float fingerLp = 0f;
                int fingerSamples = (int)(0.03f * MixSampleRate);
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    if ((k & 15) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        body.Set(240f + 900f * vel * MathF.Exp(-t / 0.09f) + 160f, 0.9f);
                    }
                    float sine = MathF.Sin(MathF.Tau * u1);
                    float tri = 4f * MathF.Abs(u2 - 0.5f) - 1f;
                    float finger = 0f;
                    if (k < fingerSamples)
                    {
                        float w = WhiteNoise(rng);
                        fingerLp += 0.22f * (w - fingerLp);
                        finger = fingerLp * fingerEnv;
                        fingerEnv *= fingerDec;
                    }
                    if (idx >= 0)
                    {
                        float s = MathF.Tanh(body.ProcessLow(sine * 0.78f + tri * 0.38f + finger) * 1.3f) * env * 0.66f * vel;
                        mixL[idx] += s;
                        mixR[idx] += s;
                    }
                    u1 += fDu; if (u1 >= 1f) u1 -= 1f;
                    u2 += triDu; if (u2 >= 1f) u2 -= 1f;
                }
                return;
            }

            if (bassType == "Acid303")
            {
                float acidDu = du0 * 0.5f; // One octave lower
                float acidU = 0f;
                var acidSvf = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.004f, 0.16f, 0.48f, 0.08f);
                float dcOff = MathF.Tanh(0.18f);

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        acidSvf.Set(180f + 2700f * MathF.Exp(-t / 0.095f), 3.8f);
                    }

                    float osc = SawBlep(acidU, acidDu) * 0.75f + PulseBlep(acidU, acidDu, 0.5f) * 0.25f;
                    float filt = acidSvf.ProcessLow(osc);
                    if (idx >= 0)
                    {
                        float s = (MathF.Tanh(filt * 1.9f + 0.18f) - dcOff) * env * 0.56f;
                        mixL[idx] += (s) * vel;
                        mixR[idx] += (s) * vel;
                    }

                    acidU += acidDu; if (acidU >= 1f) acidU -= 1f;
                }
                return;
            }

            float u = 0f;
            var svf = new SvfFilter();
            bool staticFilter = bassType is "TriSub" or "WarmSub";
            if (staticFilter) svf.Set(bassType == "WarmSub" ? 360f : 440f, 0.85f);

            var baseAdsr = bassType == "FunkFM"
                ? new FastAdsr(durationSec, 0.004f, 0.12f, 0.42f, release)
                : new FastAdsr(durationSec, 0.008f, 0.14f, 0.58f, release);
            float fmMod = 3.6f, fmDecay = MathF.Exp(-1f / (0.045f * MixSampleRate));

            for (int k = 0; k < count; k++)
            {
                int idx = startIdx + k;
                if (idx >= mixL.Length) break;
                float env = baseAdsr.Next(k);

                if ((k & 31) == 0 && !staticFilter)
                {
                    float t = k / (float)MixSampleRate;
                    float fc = bassType switch
                    {
                        "FunkFM" => 240f + 2400f * MathF.Exp(-t / 0.055f),
                        "Square" => 650f + 1350f * MathF.Exp(-t / 0.060f),
                        _        => 190f + 2150f * MathF.Exp(-t / 0.080f)
                    };
                    float q = bassType == "FunkFM" ? 1.8f : bassType == "Square" ? 1.6f : 2.2f;
                    svf.Set(fc, q);
                }

                float osc = bassType switch
                {
                    "Square"               => PulseBlep(u, du0, 0.35f) * 0.65f + MathF.Sin(MathF.Tau * u) * 0.25f,
                    "FunkFM"               => MathF.Sin(MathF.Tau * u + fmMod * MathF.Sin(MathF.Tau * 2f * u)) * 0.85f,
                    "PluckSaw" or "OctSaw" => SawBlep(u, du0) * 0.72f + MathF.Sin(MathF.Tau * u) * 0.36f,
                    "WarmSub"              => MathF.Sin(MathF.Tau * u) * 0.72f + MathF.Sin(MathF.Tau * 2f * u) * 0.18f + (4f * MathF.Abs(u - 0.5f) - 1f) * 0.25f,
                    _                      => (4f * MathF.Abs(u - 0.5f) - 1f) * 0.58f + MathF.Sin(MathF.Tau * u) * 0.52f
                };
                fmMod *= fmDecay;

                if (idx >= 0)
                {
                    float sample = MathF.Tanh(svf.ProcessLow(osc) * 1.15f) * env * 0.62f;
                    mixL[idx] += (sample) * vel;
                    mixR[idx] += (sample) * vel;
                }

                u += du0;
                if (u >= 1f) u -= 1f;
            }
        }

        // =====================================================================
        //  Resonant SVF Pad / Keys / Pluck Voices
        // =====================================================================
        static float PadRelease(string padType) =>
              padType is "ChipArp" or "Marimba" or "OrganStab" ? 0.08f
            : padType is "PluckChords" or "ProgPluck" or "VoxChop" ? 0.15f
            : padType is "GlassBell" or "StringEnsemble" or "ChoirAah" or "ShimmerPad" ? 0.90f
            : padType is "Rhodes" or "Wurli" ? 0.24f
            : padType is "Flugel" or "TapeSynth" ? 0.45f
            : 0.36f;

        /// <summary>
        /// Rendered length of a pad/key voice. Sustained voices (pads, strings, choir, bells, felt piano) render
        /// ~2.3 release time-constants past note-off so the tail has decayed to ~10% before the final fade.
        /// </summary>
        static int PadVoiceSamples(float durationSec, string padType)
        {
            float release = PadRelease(padType);
            bool sustained = padType is "WarmPad" or "ShimmerPad" or "DarkPad" or "StringEnsemble" or "ChoirAah" or "GlassBell"
                                     or "Supersaw" or "SynthBrass" or "VitalWT" or "Flugel" or "TapeSynth" or "FeltPiano"
                                     or "MusicBox" or "Kalimba" or "MultiSample";
            return (int)((durationSec + release * (sustained ? 2.3f : 1.6f)) * MixSampleRate);
        }

        [ThreadStatic] static float[]? padScratchL;
        [ThreadStatic] static float[]? padScratchR;

        /// <summary>
        /// Renders one voice into a per-thread scratch buffer, then mixes it in with a clean 10 ms linear fade at
        /// whichever comes first: the end of the voice or the end of the destination buffer. No voice can click
        /// at a release cut-off or a segment boundary, whatever its internal envelope does.
        /// </summary>
        // =====================================================================
        //  Subtle backing lead: a quiet second melody that answers the player
        // =====================================================================
        /// <summary>
        /// Plans a sparse counter-melody built only from chord tones: a repeating one-bar motif (re-voiced over each
        /// chord), an occasional arpeggio, or slow guide tones (3rds and 7ths moving by step). It sits in its own
        /// register above (or below) the player's part, refuses any pitch a semitone / major 7th away from a note the
        /// player is holding, and prefers rhythms that fall in the player's gaps.
        /// </summary>
        static List<(double Beat, double Len, int Midi, float Vel)> PlanBackingLead(DrillArrangement arr, int bars, int tonicPc,
            Func<int, int> energy, Random r, string gStyle, bool keysFill = false, Func<int, bool>? barAllowed = null)
        {
            var outNotes = new List<(double Beat, double Len, int Midi, float Vel)>();
            var player = arr.PlayerNotes ?? Array.Empty<(double Beat, double Len, int Midi, int Channel)>();
            var mel = player.Where(n => n.Channel is 0 or 3).ToArray();
            if (mel.Length == 0) mel = player;
            // Register from the player's typical range (10th-90th percentile), so one ledger-line peak doesn't push
            // the lead into the bass; the clash filter below still guards the rare extreme notes
            var sortedMidi = mel.Select(n => n.Midi).OrderBy(m => m).ToArray();
            int pHi = sortedMidi.Length > 0 ? sortedMidi[(int)(sortedMidi.Length * 0.9 - 0.01)] : 72;
            int pLo = sortedMidi.Length > 0 ? sortedMidi[(int)(sortedMidi.Length * 0.1)] : 60;

            int lo, hi;
            if (pHi + 3 <= 84) { lo = Math.Max(pHi + 3, 64); hi = Math.Min(lo + 12, 93); }      // above the player (usual)
            else if (pLo - 3 >= 67) { hi = pLo - 3; lo = hi - 12; }                             // below a very high part
            else { lo = 84; hi = 93; }                                                         // high, sparse bell territory
            if (hi - lo < 7) lo = hi - 7;
            if (keysFill && r.NextDouble() < 0.6)
            {
                // Keys fills usually stay in the chord's own register (top of the voicing) so they sound like the
                // pianist noodling between chords rather than a separate part
                lo = 62; hi = 76;
            }

            var onsets = new HashSet<int>(player.Select(n => (int)Math.Round(n.Beat * 4)));
            int Busy(int bar) => player.Count(n => n.Beat >= bar * 4.0 && n.Beat < bar * 4.0 + 4.0);

            int[] Pcs(int bar, double beat)
            {
                var c = arr.ChordAt(bar, beat);
                return c.Intervals.Select(iv => ((tonicPc + c.SemitoneOffset + iv) % 12 + 12) % 12).Distinct().ToArray();
            }
            List<int> Tones(int bar, double beat)
            {
                var pcs = Pcs(bar, beat);
                return Enumerable.Range(lo, hi - lo + 1).Where(m => Array.IndexOf(pcs, m % 12) >= 0).ToList();
            }
            // Pitch classes the backing chords actually sound at a beat, including the genre colour tones
            // (7ths, 9ths, 6ths, sus2) that ColorChord adds on top of the triad
            int[] VoicedPcs(double absBeat)
            {
                int bar = Math.Clamp((int)(absBeat / 4.0), 0, Math.Max(0, bars - 1));
                var c = ColorChord(arr.ChordAt(bar, absBeat - bar * 4.0), gStyle, arr.Seed);
                return c.Intervals.Select(iv => ((tonicPc + c.SemitoneOffset + iv) % 12 + 12) % 12).Distinct().ToArray();
            }
            bool Clashes(int m, double s, double len)
            {
                // 1) Notes on screen (every stave, including the chord zone) for their full written length
                foreach (var p in player)
                {
                    if (p.Beat >= s + len || p.Beat + Math.Max(p.Len, 0.25) <= s) continue;
                    int d = Math.Abs(m - p.Midi), ic = d % 12;
                    if (ic is 1 or 11 || d < 3) return true;
                }
                // 2) The generated chord voicing for the whole time the lead note rings (chords can change under a
                //    held note with double-time changes and pickups)
                int pc = ((m % 12) + 12) % 12;
                for (double t = s; t < s + len; t += 0.25)
                {
                    var pcs = VoicedPcs(t);
                    if (Array.IndexOf(pcs, pc) < 0) return true;            // only tones of the chord under it
                    foreach (int q in pcs) { int ic = ((pc - q) % 12 + 12) % 12; if (ic is 1 or 11) return true; }
                }
                return false;
            }
            void Add(double beat, double len, int midi, float vel)
            {
                if (beat < 0 || beat >= bars * 4.0) return;
                len = Math.Min(len, bars * 4.0 - beat);
                if (len > 0.1) outNotes.Add((beat, len, midi, vel));
            }

            double mr = r.NextDouble();
            int mode = gStyle == "ambient_cinematic" ? (mr < 0.5 ? 2 : mr < 0.8 ? 0 : 1) : (mr < 0.55 ? 0 : mr < 0.80 ? 1 : 2);
            if (keysFill) mode = mr < 0.65 ? 0 : 1;            // little motifs or broken-chord runs, never held guide tones
            double sr = r.NextDouble();
            int section = sr < 0.45 ? 0 : sr < 0.75 ? 1 : 2;   // drops / phrase answers / whole track
            bool BarOnBase(int bar) => keysFill
                ? bar % 4 >= 2 && Busy(bar) <= 4                // answer the player at phrase ends, in the gaps
                : section == 0 ? energy(bar) >= 3 : section == 1 ? bar % 4 >= 2 : true;
            bool BarOn(int bar) => BarOnBase(bar) && (barAllowed == null || barAllowed(bar));
            if (!keysFill && !Enumerable.Range(0, bars).Any(BarOn)) section = 2;

            if (mode == 0)
            {
                // One-bar rhythm cells with chord-tone degrees (0 = lowest tone of the motif)
                var cells = new (double Off, double Len, int Deg)[][]
                {
                    new[] { (0.0, 1.5, 2), (1.5, 0.5, 1), (2.0, 2.0, 0) },
                    new[] { (0.5, 0.5, 0), (1.0, 1.0, 1), (2.5, 1.5, 2) },
                    new[] { (1.0, 1.0, 2), (2.0, 0.5, 1), (2.5, 1.5, 0) },
                    new[] { (0.0, 3.0, 1), (3.0, 1.0, 2) },
                    new[] { (2.0, 0.5, 0), (2.5, 0.5, 1), (3.0, 1.0, 2) },
                    new[] { (0.0, 0.75, 0), (0.75, 0.75, 1), (1.5, 2.5, 2) },   // 3+3+2
                };
                // Pick the cell whose onsets collide least with the player's (call and response), with a little chance
                int best = 0; double bestScore = double.MaxValue;
                for (int c = 0; c < cells.Length; c++)
                {
                    double sc = r.NextDouble() * 1.5;
                    for (int bar = 0; bar < bars; bar++)
                        if (BarOn(bar))
                            foreach (var (off, _, _) in cells[c])
                                if (onsets.Contains((int)Math.Round((bar * 4 + off) * 4))) sc += 1;
                    if (sc < bestScore) { bestScore = sc; best = c; }
                }
                var cell = cells[best];
                bool invert = r.NextDouble() < 0.15;   // the odd upside-down theme
                for (int bar = 0; bar < bars; bar++)
                {
                    if (!BarOn(bar)) continue;
                    bool answerBar = bar % 2 == 1;
                    if (answerBar && (Busy(bar) >= 5 || r.NextDouble() < 0.5)) continue;   // leave space every other bar
                    foreach (var (off, len, deg0) in cell)
                    {
                        double s = bar * 4 + off;
                        if (len < 1.0 && Busy(bar) >= 6 && r.NextDouble() < 0.6) continue;
                        var tones = Tones(bar, off);
                        if (tones.Count == 0) continue;
                        int deg = (invert ? 2 - deg0 : deg0) - (answerBar ? 1 : 0);
                        int baseIdx = Math.Max(0, tones.Count / 2 - 1);
                        int idx = Math.Clamp(baseIdx + deg, 0, tones.Count - 1);
                        int chosen = -1;
                        foreach (int t in new[] { idx, idx + 1, idx - 1 })
                            if (t >= 0 && t < tones.Count && !Clashes(tones[t], s, len)) { chosen = tones[t]; break; }
                        if (chosen >= 0) Add(s, len * 0.95, chosen, 0.62f + (float)r.NextDouble() * 0.1f);
                    }
                }
            }
            else if (mode == 1)
            {
                // Occasional arpeggio: every other active bar, 8ths rising through the chord, last note held
                bool upDown = r.NextDouble() < 0.4;
                double startOff = r.NextDouble() < 0.5 ? 1.0 : 2.0;
                int count = startOff < 1.5 ? 6 : 4;
                int k = 0;
                for (int bar = 0; bar < bars; bar++)
                {
                    if (!BarOn(bar) || k++ % 2 == 0) continue;
                    var tones = Tones(bar, startOff);
                    if (tones.Count < 3) continue;
                    int start = Math.Max(0, tones.Count / 3 - 1);
                    for (int i = 0; i < count; i++)
                    {
                        double s = bar * 4 + startOff + i * 0.5;
                        var tn = Tones(bar, startOff + i * 0.5);           // follows double-time chord changes
                        if (tn.Count == 0) continue;
                        int step = upDown && i >= count / 2 + 1 ? count - i : i;
                        int m = tn[Math.Min(start + step, tn.Count - 1)];
                        double len = i == count - 1 ? 1.0 : 0.45;
                        if (!Clashes(m, s, len)) Add(s, len, m, 0.50f + 0.06f * (i % 2 == 0 ? 1 : 0));
                    }
                }
            }
            else
            {
                // Guide tones: the 3rd or 7th of each chord, moving by the smallest step, held for the chord
                int prev = (lo + hi) / 2;
                for (int bar = 0; bar < bars; bar++)
                {
                    if (!BarOn(bar)) continue;
                    var slot = arr.SlotAtBar(bar);
                    var segs = new List<(double Off, double Len)>();
                    if (slot.Pickup != null && !slot.IsAnticipation && !slot.IsPassingFill) { segs.Add((0, slot.PickupBeat)); segs.Add((slot.PickupBeat, 4 - slot.PickupBeat)); }
                    else segs.Add((0, slot.Pickup != null ? slot.PickupBeat : 4.0));
                    foreach (var (off, len) in segs)
                    {
                        var c = arr.ChordAt(bar, off);
                        var guide = c.Intervals.Select(iv => ((iv % 12) + 12) % 12).Where(iv => iv is 3 or 4 or 10 or 11).ToList();
                        if (guide.Count == 0) guide = c.Intervals.Select(iv => ((iv % 12) + 12) % 12).Where(iv => iv == 7).ToList();
                        var pcs = guide.Select(iv => (tonicPc + c.SemitoneOffset + iv) % 12).ToArray();
                        var cands = Enumerable.Range(lo, hi - lo + 1).Where(m => Array.IndexOf(pcs, m % 12) >= 0)
                                              .OrderBy(m => Math.Abs(m - prev)).ToList();
                        double s = bar * 4 + off + (r.NextDouble() < 0.3 ? 0.5 : 0.0);
                        double l = bar * 4 + off + len - s;
                        foreach (int m in cands)
                            if (!Clashes(m, s, l)) { Add(s, l * 0.96, m, 0.50f); prev = m; break; }
                    }
                }
            }
            return outNotes;
        }

        /// <summary>
        /// Soft lead voices for the backing counter-melody: SineLead, TriLead (flute-like), SoftSaw (two detuned,
        /// filtered saws), PluckLead (filter-decay pluck) and BellLead (inharmonic FM bell). Delayed vibrato on the
        /// sustained types. Renders the whole release and fades the last 10 ms, so no tail can click.
        /// </summary>
        static void RenderLeadVoice(float[] outL, float[] outR, int midi, int startIdx, float durSec, string type, float pan, float vel, Random r)
        {
            if (startIdx < 0 || startIdx >= outL.Length) return;
            float f0 = MidiToFreq(midi);
            float rel = type switch { "BellLead" => 0.9f, "GlassLead" => 1.0f, "PluckLead" => 0.30f, _ => 0.16f };
            int noteOff = (int)(durSec * MixSampleRate);
            int count = noteOff + (int)(rel * 3f * MixSampleRate);
            int n = Math.Min(count, outL.Length - startIdx);
            if (n <= 0) return;
            bool sustainType = type is "SineLead" or "TriLead" or "SoftSaw";
            float atk = type switch { "SineLead" => 0.030f, "TriLead" => 0.040f, "SoftSaw" => 0.035f, "GlassLead" => 0.006f, _ => 0.002f };
            float gL = MathF.Sqrt(0.5f * (1f - pan)), gR = MathF.Sqrt(0.5f * (1f + pan));
            float vibRate = 4.8f + (float)r.NextDouble() * 0.7f, vibDelay = 0.25f;
            float relCoef = MathF.Exp(-1f / (rel * MixSampleRate));
            double ph = r.NextDouble(), ph2 = r.NextDouble(), phm = 0;
            float lp1 = 0f, lp2 = 0f, relEnv = 1f;
            float fixedLp = type == "SoftSaw" ? 1f - MathF.Exp(-MathF.Tau * MathF.Min(2600f, f0 * 5f) / MixSampleRate)
                          : 1f - MathF.Exp(-MathF.Tau * MathF.Min(5000f, f0 * 6f) / MixSampleRate);
            for (int k = 0; k < n; k++)
            {
                float t = k / (float)MixSampleRate;
                float a = t < atk ? t / atk : 1f;
                float body = type switch
                {
                    "BellLead"  => MathF.Exp(-t / 0.8f),
                    "GlassLead" => 0.75f * MathF.Exp(-t / 1.3f) + 0.25f * MathF.Exp(-t / 0.25f),
                    "PluckLead" => 0.8f * MathF.Exp(-t / 0.22f) + 0.2f * MathF.Exp(-t / 0.9f),
                    _           => 0.85f + 0.15f * MathF.Exp(-t / 0.15f),
                };
                if (k >= noteOff) relEnv *= relCoef;
                float env = a * body * relEnv;
                float vib = sustainType && t > vibDelay ? 0.0035f * MathF.Min(1f, (t - vibDelay) / 0.3f) * MathF.Sin(MathF.Tau * vibRate * t) : 0f;
                float f = f0 * (1f + vib);
                ph += f / MixSampleRate; if (ph >= 1.0) ph -= 1.0;
                float s;
                switch (type)
                {
                    case "TriLead":
                        s = 4f * MathF.Abs((float)ph - 0.5f) - 1f;
                        lp1 += fixedLp * (s - lp1); s = lp1 + 0.04f * WhiteNoise(r) * a;   // a breath of air
                        break;
                    case "SoftSaw":
                        ph2 += f * 1.0035 / MixSampleRate; if (ph2 >= 1.0) ph2 -= 1.0;
                        s = (float)(ph * 2 - 1) * 0.5f + (float)(ph2 * 2 - 1) * 0.5f;
                        lp1 += fixedLp * (s - lp1); lp2 += fixedLp * (lp1 - lp2); s = lp2 * 1.4f;
                        break;
                    case "PluckLead":
                    {
                        float cut = 1f - MathF.Exp(-MathF.Tau * (500f + 4500f * MathF.Exp(-t / 0.09f)) / MixSampleRate);
                        s = (float)(ph * 2 - 1);
                        lp1 += cut * (s - lp1); lp2 += cut * (lp1 - lp2); s = lp2 * 1.3f;
                        break;
                    }
                    case "BellLead":
                    {
                        // Whole-number FM ratio keeps every partial on the harmonic series, so the bell reads in tune
                        phm += f * 3.0 / MixSampleRate; if (phm >= 1.0) phm -= 1.0;
                        float index = 1.8f * MathF.Exp(-t / 0.22f) + 0.22f;
                        s = MathF.Sin((float)(ph * Math.Tau) + index * MathF.Sin((float)(phm * Math.Tau)));
                        break;
                    }
                    case "GlassLead":
                    {
                        // Softened glass bell: 1:4 FM (odd harmonics, glassy but tuned), gentle index, octave shimmer
                        phm += f * 4.0 / MixSampleRate; if (phm >= 1.0) phm -= 1.0;
                        float index = 0.9f * MathF.Exp(-t / 0.30f) + 0.12f;
                        s = 0.9f * MathF.Sin((float)(ph * Math.Tau) + index * MathF.Sin((float)(phm * Math.Tau)))
                          + 0.10f * MathF.Sin((float)(ph * 2 * Math.Tau)) * MathF.Exp(-t / 0.6f);
                        break;
                    }
                    default: // SineLead
                        s = 0.85f * (MathF.Sin((float)(ph * Math.Tau)) + 0.08f * MathF.Sin((float)(ph * 2 * Math.Tau)));
                        break;
                }
                float fade = k > n - 441 ? (n - k) / 441f : 1f;
                float o = s * env * vel * 0.25f * fade;
                outL[startIdx + k] += o * gL;
                outR[startIdx + k] += o * gR;
            }
        }

        static void RenderPadVoice(float[] mixL, float[] mixR, int midi, int startIdx, float durationSec, string padType, float pan, float vel, Random rng, WavetableBank? activeWt, MultiSampleBank? activeMs)
        {
            int count = PadVoiceSamples(durationSec, padType);
            int n = Math.Min(count, mixL.Length - startIdx);
            if (n <= 0 || count <= 0) return;
            if (padScratchL == null || padScratchL.Length < count)
            {
                int cap = Math.Max(count, 1 << 16);
                padScratchL = new float[cap];
                padScratchR = new float[cap];
            }
            var sL = padScratchL; var sR = padScratchR!;
            Array.Clear(sL, 0, count);
            Array.Clear(sR, 0, count);
            RenderPadVoiceCore(sL, sR, midi, 0, durationSec, padType, pan, vel, rng, activeWt, activeMs);
            int fade = Math.Min(441, n);
            int fadeFrom = n - fade;
            int k0 = Math.Max(0, -startIdx);
            for (int k = k0; k < n; k++)
            {
                float gk = k >= fadeFrom ? (n - k) / (float)fade : 1f;
                mixL[startIdx + k] += sL[k] * gk;
                mixR[startIdx + k] += sR[k] * gk;
            }
        }

        static void RenderPadVoiceCore(float[] mixL, float[] mixR, int midi, int startIdx, float durationSec, string padType, float pan, float vel, Random rng, WavetableBank? activeWt, MultiSampleBank? activeMs)
        {
            float release = PadRelease(padType);
            int count = PadVoiceSamples(durationSec, padType);
            // Last 10 ms of every new-style voice fades linearly to zero so a release cut short never clicks
            int tailFrom = count - 441;
            float Tail(int k) => k > tailFrom ? Math.Max(0f, (count - k) / 441f) : 1f;
            int fadeEnd = Math.Min(count, mixL.Length - startIdx);
            int fadeStart = fadeEnd - 440;
            float f0 = MidiToFreq(midi);
            float padTrim = padType switch
            {
                "Supersaw"    => 0.65f, // 65% volume (~ -3.7 dB)
                "SynthBrass"  => 0.90f,
                "ShimmerPad"  => 0.25f,
                "DarkPad"     => 0.60f,
                "PluckChords" => 0.80f,
                "Flugel"      => 0.85f,
                "TapeSynth"   => 0.80f,
                _             => 1.00f, // Everything else stays unchanged
            };

            float outVel = vel * padTrim;
            float baseAngle = (Math.Clamp(pan, -1f, 1f) + 1f) * (MathF.PI * 0.25f);
            float gL = MathF.Cos(baseAngle) * outVel;
            float gR = MathF.Sin(baseAngle) * outVel;
            // --- 1. Multi-Sampled Vital / DAW Patch ---
            if (padType == "MultiSample" && activeMs != null && activeMs.Zones.Count > 0)
            {
                MultiSampleZone best = activeMs.Zones[0];
                int bestDist = int.MaxValue;
                foreach (var z in activeMs.Zones)
                {
                    int d = Math.Abs(z.RootMidi - midi);
                    if (d < bestDist) { bestDist = d; best = z; }
                }

                float[] src = best.Samples;
                double ratio = Math.Pow(2.0, (midi - best.RootMidi) / 12.0);
                double pos = 0.0;
                float rel = 0.30f;
                int msCount = Math.Min((int)((durationSec + rel) * MixSampleRate), (int)((src.Length - 3) / Math.Max(0.1, ratio)));
                var adsr = new FastAdsr(durationSec, 0.008f, 0.35f, 0.85f, rel);

                for (int k = 0; k < msCount; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    int i1 = (int)pos;
                    if (i1 >= src.Length - 2) break;
                    int i0 = Math.Max(0, i1 - 1);
                    int i2 = i1 + 1;
                    int i3 = Math.Min(src.Length - 1, i1 + 2);
                    float f = (float)(pos - i1);

                    float y0 = src[i0], y1 = src[i1], y2 = src[i2], y3 = src[i3];
                    float c0 = y1;
                    float c1 = 0.5f * (y2 - y0);
                    float c2 = y0 - 2.5f * y1 + 2f * y2 - 0.5f * y3;
                    float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
                    float interp = ((c3 * f + c2) * f + c1) * f + c0;

                    if (idx >= 0)
                    {
                        float s = interp * env * 0.34f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                    pos += ratio;
                }
                return;
            }

            // --- 2. Vital Wavetable Oscillator ---
            if (padType == "VitalWT" && activeWt != null)
            {
                float[] ph = { (float)rng.NextDouble(), (float)rng.NextDouble(), (float)rng.NextDouble() };
                float[] dus = { MidiToFreq(midi, -9f) / MixSampleRate, f0 / MixSampleRate, MidiToFreq(midi, 9f) / MixSampleRate };
                var svf = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.010f, 0.24f, 0.60f, 0.26f);
                float lfoStart = (float)(rng.NextDouble() * MathF.Tau);
                float morph = 0.8f;

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float fc = 480f + 2600f * MathF.Exp(-t / 0.18f) + 420f * MathF.Sin(lfoStart + MathF.Tau * 0.45f * t);
                        svf.Set(fc, 1.85f);
                        morph = Math.Clamp(0.22f + 0.58f * MathF.Exp(-t / 0.25f) + 0.20f * MathF.Sin(lfoStart + MathF.Tau * 0.35f * t), 0f, 1f);
                    }

                    float sum = SampleWavetable(activeWt, ph[0], morph)
                              + SampleWavetable(activeWt, ph[1], morph)
                              + SampleWavetable(activeWt, ph[2], morph);
                    ph[0] += dus[0]; if (ph[0] >= 1f) ph[0] -= 1f;
                    ph[1] += dus[1]; if (ph[1] >= 1f) ph[1] -= 1f;
                    ph[2] += dus[2]; if (ph[2] >= 1f) ph[2] -= 1f;

                    if (idx >= 0)
                    {
                        float s = svf.ProcessLow(sum * 0.577f) * env * 0.27f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                }
                return;
            }

            // --- 3. Karplus-Strong Acoustic / Nylon Plucked String ---
            if (padType == "PluckGuitar")
            {
                float period = MixSampleRate / f0;
                int bufLen = (int)MathF.Ceiling(period) + 4;
                float[] ring = new float[bufLen];

                // Excitation: mostly the triangular string shape of a finger pluck (pluck point ~1/5 along the
                // string) with some filtered noise for the flesh/nail texture, instead of pure noise, so the
                // attack sounds like a string rather than a burst of hiss
                float excLp = 0f, mean = 0f;
                float bright = 0.26f + vel * 0.22f;
                int pBuf = Math.Max(2, (int)period);
                float pluckAt = 0.18f + 0.06f * (float)rng.NextDouble();
                for (int i = 0; i < bufLen; i++)
                {
                    float w = (float)(rng.NextDouble() * 2.0 - 1.0);
                    excLp += bright * (w - excLp);
                    float x = (i % pBuf) / (float)pBuf;
                    float tri = x < pluckAt ? x / pluckAt : (1f - x) / (1f - pluckAt);
                    ring[i] = 0.75f * (tri * 2f - 1f) * 0.8f + 0.45f * excLp;
                    mean += ring[i];
                }
                mean /= bufLen;
                for (int i = 0; i < bufLen; i++) ring[i] -= mean;

                int pickDelay = Math.Max(1, (int)(period * 0.18f));
                float[] combed = new float[bufLen];
                for (int i = 0; i < bufLen; i++)
                    combed[i] = ring[i] - 0.45f * ring[(i - pickDelay + bufLen) % bufLen];
                ring = combed;

                // Low strings ring longer than high ones (T60 ~5 s at 82 Hz, ~1.5 s near 1 kHz)
                float t60 = Math.Clamp(5.2f * MathF.Sqrt(82f / f0), 1.3f, 5.5f);
                float rho = MathF.Pow(0.001f, 1f / Math.Max(1f, f0 * t60));
                int wr = 0;
                float lp = 0f;
                // The one-pole loop filter adds its own delay, which made higher notes go flat; subtract its
                // phase delay at the fundamental so every string is in tune
                const float loopA = 0.44f;
                float wT = MathF.Tau * f0 / MixSampleRate;
                float lpDelay = MathF.Atan2((1f - loopA) * MathF.Sin(wT), 1f - (1f - loopA) * MathF.Cos(wT)) / wT;
                float readDelay = Math.Max(2f, period - lpDelay);
                // Second polarisation: the same string vibrating perpendicular to the top, a hair sharper and
                // dying faster; mixing it in gives the natural two-stage decay and gentle beating of a real string
                float[] ring2 = (float[])ring.Clone();
                int wr2 = 0; float lp2 = 0f;
                float readDelay2 = readDelay * MathF.Pow(2f, -1.2f / 1200f);
                float rho2 = MathF.Pow(0.001f, 1f / Math.Max(1f, f0 * t60 * 0.45f));
                var mode3 = new SvfFilter(); mode3.Set(390f, 3.0f);
                // Velocity-mapped top end, two body resonances (air ~105 Hz, top plate ~230 Hz), a few cents of
                // pitch glide as the string settles after the pluck, and a short burst of fingertip noise
                var body = new SvfFilter(); body.Set(1500f + 1300f * vel, 0.8f);
                var air = new SvfFilter(); air.Set(105f, 2.2f);
                var plate = new SvfFilter(); plate.Set(228f, 2.6f);
                var finger = new SvfFilter(); finger.Set(2800f, 1.1f);
                float glide = 0.004f + 0.004f * vel, glideDec = MathF.Exp(-1f / (0.035f * MixSampleRate));
                float fingerEnv = 0.05f + 0.05f * vel, fingerDec = MathF.Exp(-1f / (0.004f * MixSampleRate));
                int noteSamples = (int)(durationSec * MixSampleRate);
                float relEnv = 1f, relCoef = MathF.Exp(-1f / (0.16f * MixSampleRate));

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;

                    float rPos = wr - readDelay * (1f - glide);
                    float rPos2 = wr2 - readDelay2 * (1f - glide);
                    glide *= glideDec;
                    if (rPos2 < 0f) rPos2 += bufLen;
                    int j0 = (int)rPos2 % bufLen, j1 = (j0 + 1) % bufLen;
                    float fr2 = rPos2 - (int)rPos2;
                    float delayed2 = ring2[j0] * (1f - fr2) + ring2[j1] * fr2;
                    lp2 += loopA * (delayed2 - lp2);
                    ring2[wr2] = lp2 * rho2;
                    wr2 = (wr2 + 1 == bufLen) ? 0 : wr2 + 1;
                    if (rPos < 0f) rPos += bufLen;
                    int i0 = (int)rPos % bufLen;
                    int i1 = (i0 + 1) % bufLen;
                    float frac = rPos - (int)rPos;
                    float delayed = ring[i0] * (1f - frac) + ring[i1] * frac;

                    lp += loopA * (delayed - lp);
                    ring[wr] = lp * rho;
                    delayed = delayed * 0.78f + delayed2 * 0.30f;
                    wr = (wr + 1 == bufLen) ? 0 : wr + 1;

                    if (k >= noteSamples) relEnv *= relCoef;
                    if (idx >= 0)
                    {
                        float fn = 0f;
                        if (fingerEnv > 1e-4f) { fn = finger.ProcessBand(WhiteNoise(rng)) * fingerEnv; fingerEnv *= fingerDec; }
                        float shaped = body.ProcessLow(delayed) + 0.30f * air.ProcessBand(delayed) + 0.22f * plate.ProcessBand(delayed)
                                     + 0.12f * mode3.ProcessBand(delayed);
                        float s = (MathF.Tanh(shaped * 1.1f) / 1.1f + fn) * relEnv * 0.40f * Tail(k);
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                }
                return;
            }

            // --- 4. Hammond Drawbar Organ ---
            if (padType == "DrawbarOrgan")
            {
                float[] ratios = { 0.5f, 1.5f, 1f, 2f, 3f, 4f };
                float[] weights = { 0.55f, 0.25f, 0.85f, 0.50f, 0.22f, 0.28f };
                float[] ph = new float[ratios.Length];
                float[] dus = new float[ratios.Length];
                int activeHarm = 0;
                for (int i = 0; i < ratios.Length; i++)
                {
                    if (f0 * ratios[i] < 14000f)
                    {
                        ph[activeHarm] = (float)rng.NextDouble();
                        dus[activeHarm] = (f0 * ratios[i]) / MixSampleRate;
                        weights[activeHarm] = weights[i];
                        activeHarm++;
                    }
                }

                var adsr = new FastAdsr(durationSec, 0.005f, 0.08f, 0.92f, 0.14f);
                int clickSamples = (int)(0.007f * MixSampleRate);
                float clickEnv = 0.25f, clickDec = MathF.Exp(-1f / (0.002f * MixSampleRate));
                float vibrato = 1f, lGainL = gL, lGainR = gR;

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float lfo = MathF.Sin(MathF.Tau * 5.8f * t);
                        vibrato = 1f + 0.0032f * lfo;
                        float ang = (Math.Clamp(pan + lfo * 0.38f, -1f, 1f) + 1f) * (MathF.PI * 0.25f);
                        lGainL = MathF.Cos(ang) * vel;
                        lGainR = MathF.Sin(ang) * vel;
                    }

                    float sum = 0f;
                    for (int i = 0; i < activeHarm; i++)
                    {
                        sum += weights[i] * MathF.Sin(MathF.Tau * ph[i]);
                        ph[i] += dus[i] * vibrato;
                        if (ph[i] >= 1f) ph[i] -= 1f;
                    }

                    float click = 0f;
                    if (k < clickSamples)
                    {
                        click = ((float)(rng.NextDouble() * 2.0 - 1.0)) * clickEnv;
                        clickEnv *= clickDec;
                    }

                    if (idx >= 0)
                    {
                        float tone = MathF.Tanh((sum * 0.42f + click) * 1.15f) * env * 0.26f;
                        mixL[idx] += tone * lGainL;
                        mixR[idx] += tone * lGainR;
                    }
                }
                return;
            }

            // --- 5. Intimate Felt Piano ---
            // Two slightly detuned strings per note (unison beating), partials that die faster the higher they are,
            // a felt-hammer brightness filter that is velocity-mapped and closes as the note rings, a two-stage
            // (prompt + aftersound) decay, and a soft damper thud on key-off.
            if (padType == "FeltPiano")
            {
                const int NP = 5;
                float pitchScale = Math.Clamp(MathF.Pow(2f, (60 - midi) / 24f), 0.45f, 2.2f);
                float[] ratios = { 1f, 2.0012f, 3.0045f, 4.011f, 5.021f };
                float[] amps = { 1f, 0.46f * (0.6f + 0.6f * vel), 0.20f * (0.4f + 0.8f * vel), 0.09f * vel, 0.045f * vel };
                float[] envP = new float[NP], decP = new float[NP];
                float[] phA = new float[NP], phB = new float[NP], duA = new float[NP], duB = new float[NP];
                float detC = 0.8f + (float)rng.NextDouble() * 0.9f;
                for (int i = 0; i < NP; i++)
                {
                    float fr = f0 * ratios[i];
                    envP[i] = fr < 9000f ? amps[i] : 0f;
                    duA[i] = fr * (1f - detC * 0.000289f) / MixSampleRate;
                    duB[i] = fr * (1f + detC * 0.000289f) / MixSampleRate;
                    phA[i] = (float)rng.NextDouble(); phB[i] = (float)rng.NextDouble();
                    float tau = Math.Clamp(1.7f * pitchScale / (1f + i * 0.9f), 0.12f, 3.6f);
                    decP[i] = MathF.Exp(-1f / (tau * MixSampleRate));
                }
                float promptDec = MathF.Exp(-1f / (0.42f * pitchScale * MixSampleRate));
                float afterDec = MathF.Exp(-1f / (3.4f * pitchScale * MixSampleRate));
                float prompt = 0.62f, after = 0.38f;

                float hammerBright = 650f + 2300f * vel * vel;
                var feltLpf = new SvfFilter();
                float thumpLp = 0f, thumpEnv = 0.45f + 0.25f * vel, thumpDec = MathF.Exp(-1f / (0.009f * MixSampleRate));
                int thumpSamples = (int)(0.035f * MixSampleRate);
                int noteSamples = (int)(durationSec * MixSampleRate);
                float att = 0f, attStep = 1f / (0.004f * MixSampleRate);
                float relEnv = 1f, relCoef = MathF.Exp(-1f / (0.11f * MixSampleRate));
                float damperEnv = 0f, damperDec = MathF.Exp(-1f / (0.030f * MixSampleRate)), damperLp = 0f;
                // Lower notes sit slightly left, higher notes slightly right, like sitting at the keyboard
                float pAng = (Math.Clamp(pan * 0.7f + (midi - 60) / 48f * 0.4f, -1f, 1f) + 1f) * (MathF.PI * 0.25f);
                float pL = MathF.Cos(pAng) * outVel, pR = MathF.Sin(pAng) * outVel;

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        feltLpf.Set(f0 * 1.4f + hammerBright * (0.35f + 0.65f * MathF.Exp(-t / (0.30f * pitchScale))), 0.70f);
                    }
                    if (att < 1f) att = MathF.Min(1f, att + attStep);
                    if (k == noteSamples) damperEnv = 0.05f + 0.05f * vel;
                    if (k >= noteSamples) relEnv *= relCoef;

                    float sum = 0f;
                    for (int i = 0; i < NP; i++)
                    {
                        if (envP[i] <= 1e-5f) continue;
                        sum += (MathF.Sin(MathF.Tau * phA[i]) + MathF.Sin(MathF.Tau * phB[i])) * envP[i];
                        envP[i] *= decP[i];
                        phA[i] += duA[i]; if (phA[i] >= 1f) phA[i] -= 1f;
                        phB[i] += duB[i]; if (phB[i] >= 1f) phB[i] -= 1f;
                    }
                    float body = (prompt + after) * att;
                    prompt *= promptDec; after *= afterDec;

                    float thump = 0f;
                    if (k < thumpSamples)
                    {
                        thumpLp += 0.09f * (WhiteNoise(rng) - thumpLp);
                        thump = thumpLp * thumpEnv;
                        thumpEnv *= thumpDec;
                    }
                    if (damperEnv > 1e-4f)
                    {
                        damperLp += 0.05f * (WhiteNoise(rng) - damperLp);
                        thump += damperLp * damperEnv;
                        damperEnv *= damperDec;
                    }

                    if (idx >= 0)
                    {
                        float x = feltLpf.ProcessLow(sum * 0.31f * body * relEnv + thump);
                        float s = MathF.Tanh(x * 1.25f) * 0.44f * Tail(k);
                        mixL[idx] += s * pL;
                        mixR[idx] += s * pR;
                    }
                }
                return;
            }

            // --- 5b. Rhodes / electric piano ---
            // 1:1 FM body whose index grows with velocity squared (the "bark"), an inharmonic tine transient,
            // pitch-dependent two-stage decay, asymmetric pickup saturation, stereo tremolo, slow pitch drift,
            // and a damper thunk when the key is released.
            if (padType == "Rhodes")
            {
                float v = Math.Clamp(vel, 0.05f, 1.2f);
                float bark = v * v;
                float pitchScale = Math.Clamp(MathF.Pow(2f, (60 - midi) / 24f), 0.5f, 2.0f);
                float rhIdx = 0.55f + 1.9f * bark;
                float rhDec = MathF.Exp(-1f / (0.20f * pitchScale * MixSampleRate));
                float rhFloor = 0.18f + 0.22f * bark;
                float tineRatio = f0 * 7.15f < 11000f ? 7.15f : 3.98f;
                float tineEnv = 0.06f + 0.16f * bark, tineDec = MathF.Exp(-1f / (0.028f * MixSampleRate));
                float a1 = 0.68f, a1d = MathF.Exp(-1f / (1.05f * pitchScale * MixSampleRate));
                float a2 = 0.32f, a2d = MathF.Exp(-1f / (4.2f * pitchScale * MixSampleRate));
                float att = 0f, attStep = 1f / (0.003f * MixSampleRate);
                int noteSamples = (int)(durationSec * MixSampleRate);
                float relEnv = 1f, relCoef = MathF.Exp(-1f / (0.085f * MixSampleRate));
                float thunk = 0f, thunkDec = MathF.Exp(-1f / (0.022f * MixSampleRate)), thunkLp = 0f;
                float u1 = (float)rng.NextDouble(), uT = 0f;
                float driftPh = (float)(rng.NextDouble() * MathF.Tau), tremPh = (float)(rng.NextDouble() * MathF.Tau);
                float tremRate = 3.6f + (float)rng.NextDouble() * 1.0f;
                float vDu = f0 / MixSampleRate, dcX = 0f, dcY = 0f;
                float rL = gL, rR = gR;
                float drive = 1.05f + 0.55f * bark;

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float cents = 1.4f * MathF.Sin(driftPh + MathF.Tau * 0.23f * t);
                        vDu = f0 * (1f + cents * 0.0005776f) / MixSampleRate;
                        float tp = Math.Clamp(pan + MathF.Sin(tremPh + MathF.Tau * tremRate * t) * 0.24f, -1f, 1f);
                        float ang = (tp + 1f) * (MathF.PI * 0.25f);
                        rL = MathF.Cos(ang) * outVel; rR = MathF.Sin(ang) * outVel;
                    }
                    if (att < 1f) att = MathF.Min(1f, att + attStep);
                    if (k == noteSamples) thunk = 0.035f + 0.04f * v;
                    if (k >= noteSamples) relEnv *= relCoef;

                    float idxNow = rhFloor + rhIdx;
                    float body = MathF.Sin(MathF.Tau * u1 + idxNow * MathF.Sin(MathF.Tau * u1));
                    float tine = MathF.Sin(MathF.Tau * uT) * tineEnv;
                    rhIdx *= rhDec; tineEnv *= tineDec;
                    float amp = (a1 + a2) * att * relEnv;
                    a1 *= a1d; a2 *= a2d;

                    float x = (body * amp + tine * att) * drive;
                    // Asymmetric pickup: the positive half compresses a little earlier than the negative half
                    float y = x >= 0f ? MathF.Tanh(x * 1.15f) : MathF.Tanh(x * 0.92f);
                    // One-pole DC blocker removes the offset the asymmetry introduces
                    float dc = y - dcX + 0.995f * dcY; dcX = y; dcY = dc;

                    if (thunk > 1e-4f)
                    {
                        thunkLp += 0.03f * (WhiteNoise(rng) - thunkLp);
                        dc += (thunkLp * 2.5f + MathF.Sin(MathF.Tau * u1) * 0.4f) * thunk;
                        thunk *= thunkDec;
                    }

                    if (idx >= 0)
                    {
                        float s = dc * 0.27f * Tail(k);
                        mixL[idx] += s * rL;
                        mixR[idx] += s * rR;
                    }
                    u1 += vDu; if (u1 >= 1f) u1 -= 1f;
                    uT += vDu * tineRatio; if (uT >= 1f) uT -= 1f;
                }
                return;
            }

            // --- 5c. Wurlitzer reed piano ---
            // A struck reed is mostly odd-free with a strong 2nd harmonic; harder hits add the gritty "bark"
            // (pushed through a soft clipper), a velocity-mapped tone filter, and the classic amplitude tremolo.
            if (padType == "Wurli")
            {
                float v = Math.Clamp(vel, 0.05f, 1.2f);
                float bark = v * v;
                float pitchScale = Math.Clamp(MathF.Pow(2f, (60 - midi) / 24f), 0.5f, 2.0f);
                var tone = new SvfFilter();
                float att = 0f, attStep = 1f / (0.002f * MixSampleRate);
                float decEnv = 1f, sustain = 0.30f, decCoef = MathF.Exp(-1f / (0.85f * pitchScale * MixSampleRate));
                int noteSamples = (int)(durationSec * MixSampleRate);
                float relEnv = 1f, relCoef = MathF.Exp(-1f / (0.065f * MixSampleRate));
                float barkEnv = bark, barkDec = MathF.Exp(-1f / (0.16f * MixSampleRate));
                float u1 = (float)rng.NextDouble();
                float tremPh = (float)(rng.NextDouble() * MathF.Tau), trem = 1f;
                float clickEnv = 0.04f * v, clickDec = MathF.Exp(-1f / (0.0025f * MixSampleRate));
                float du1 = f0 / MixSampleRate;

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        tone.Set(f0 * 2f + (700f + 2600f * bark) * (0.4f + 0.6f * MathF.Exp(-t / 0.25f)), 0.75f);
                        trem = 1f - 0.16f * (0.5f + 0.5f * MathF.Sin(tremPh + MathF.Tau * 5.4f * t));
                    }
                    if (att < 1f) att = MathF.Min(1f, att + attStep);
                    decEnv = sustain + (decEnv - sustain) * decCoef;
                    if (k >= noteSamples) relEnv *= relCoef;

                    float s1 = MathF.Sin(MathF.Tau * u1);
                    float reed = s1 + (0.22f + 0.30f * barkEnv) * MathF.Sin(MathF.Tau * 2f * u1)
                                    + 0.06f * MathF.Sin(MathF.Tau * 3f * u1);
                    float x = MathF.Tanh(reed * (1f + 2.2f * barkEnv)) / (1f + 0.6f * barkEnv);
                    barkEnv *= barkDec;
                    float click = WhiteNoise(rng) * clickEnv; clickEnv *= clickDec;

                    if (idx >= 0)
                    {
                        float s = tone.ProcessLow(x * att * decEnv * relEnv * trem + click) * 0.29f * Tail(k);
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                    u1 += du1; if (u1 >= 1f) u1 -= 1f;
                }
                return;
            }

            // --- 5d. Muted flugelhorn pad ---
            // Breathy, round brass: a lip scoop into pitch, a slow "bloom" where the tone filter opens with
            // velocity, delayed vibrato that only arrives once the note has settled, and a little breath noise.
            if (padType == "Flugel")
            {
                float v = Math.Clamp(vel, 0.05f, 1.2f);
                var lp1 = new SvfFilter(); var lp2 = new SvfFilter();
                var breathBp = new SvfFilter(); breathBp.Set(Math.Min(f0 * 3f, 3200f), 1.2f);
                var adsr = new FastAdsr(durationSec, 0.11f + 0.05f * (1f - v), 0.55f, 0.82f, release * 0.4f);
                float u1 = (float)rng.NextDouble(), u2 = (float)rng.NextDouble();
                float vibPh = (float)(rng.NextDouble() * MathF.Tau);
                float vibRate = 4.6f + (float)rng.NextDouble() * 0.8f;
                float scoop = -(14f + 10f * (float)rng.NextDouble());
                float vDu = f0 / MixSampleRate;
                float ang0 = (Math.Clamp(pan * 0.8f, -1f, 1f) + 1f) * (MathF.PI * 0.25f);

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float vibAmt = Math.Clamp((t - 0.35f) / 0.6f, 0f, 1f) * 9f;
                        float cents = scoop * MathF.Exp(-t / 0.055f) + vibAmt * MathF.Sin(vibPh + MathF.Tau * vibRate * t);
                        vDu = f0 * (1f + cents * 0.0005776f) / MixSampleRate;
                        float bloom = 1f - MathF.Exp(-t / 0.12f);
                        float fc = f0 * 1.3f + (380f + 1500f * v) * bloom * (0.55f + 0.45f * env);
                        lp1.Set(Math.Min(fc, 3000f), 0.62f); lp2.Set(Math.Min(fc * 1.15f, 3400f), 0.62f);
                    }
                    float saw = SawBlep(u1, vDu);
                    float pul = PulseBlep(u2, vDu * 1.002f, 0.42f);
                    float src = saw * 0.62f + pul * 0.30f;
                    float breath = breathBp.ProcessBand(WhiteNoise(rng)) * (0.05f + 0.06f * (1f - env));
                    float x = lp2.ProcessLow(lp1.ProcessLow(src)) + breath;

                    if (idx >= 0)
                    {
                        float s = MathF.Tanh(x * 1.3f) * env * 0.25f * outVel * Tail(k);
                        mixL[idx] += s * MathF.Cos(ang0);
                        mixR[idx] += s * MathF.Sin(ang0);
                    }
                    u1 += vDu; if (u1 >= 1f) u1 -= 1f;
                    u2 += vDu * 1.002f; if (u2 >= 1f) u2 -= 1f;
                }
                return;
            }

            // --- 5e. Warm analog tape synth ---
            // Two detuned saws split left/right plus a sine sub, each side through its own 4-pole low-pass whose
            // cutoff follows velocity and a soft filter envelope, then tape wow/flutter and gentle tanh saturation.
            if (padType == "TapeSynth")
            {
                float v = Math.Clamp(vel, 0.05f, 1.2f);
                var aL = new SvfFilter(); var bL = new SvfFilter(); var aR = new SvfFilter(); var bR = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.022f, 0.70f, 0.72f, release * 0.4f);
                float uA = (float)rng.NextDouble(), uB = (float)rng.NextDouble(), uS = (float)rng.NextDouble();
                float wowPh = (float)(rng.NextDouble() * MathF.Tau), flutPh = (float)(rng.NextDouble() * MathF.Tau);
                float duA = MidiToFreq(midi, -7f) / MixSampleRate, duB = MidiToFreq(midi, 7f) / MixSampleRate;
                float duS = f0 * 0.5f / MixSampleRate;
                float mod = 1f;
                float cutBase = 420f + 1900f * MathF.Pow(v, 1.5f);

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float cents = 5.5f * MathF.Sin(wowPh + MathF.Tau * 0.55f * t) + 1.1f * MathF.Sin(flutPh + MathF.Tau * 6.8f * t);
                        mod = 1f + cents * 0.0005776f;
                        float fc = f0 * 1.2f + cutBase * (0.45f + 0.55f * MathF.Exp(-t / 0.6f));
                        aL.Set(fc, 0.72f); bL.Set(fc, 0.72f); aR.Set(fc * 1.04f, 0.72f); bR.Set(fc * 1.04f, 0.72f);
                    }
                    float sA = SawBlep(uA, duA * mod), sB = SawBlep(uB, duB * mod);
                    float sub = midi >= 52 ? MathF.Sin(MathF.Tau * uS) * 0.28f : 0f;
                    float xl = bL.ProcessLow(aL.ProcessLow(sA * 0.55f + sB * 0.20f)) + sub;
                    float xr = bR.ProcessLow(aR.ProcessLow(sB * 0.55f + sA * 0.20f)) + sub;

                    if (idx >= 0)
                    {
                        float e = env * 0.26f * Tail(k);
                        mixL[idx] += MathF.Tanh(xl * 1.35f) * e * gL;
                        mixR[idx] += MathF.Tanh(xr * 1.35f) * e * gR;
                    }
                    uA += duA * mod; if (uA >= 1f) uA -= 1f;
                    uB += duB * mod; if (uB >= 1f) uB -= 1f;
                    uS += duS * mod; if (uS >= 1f) uS -= 1f;
                }
                return;
            }

            // --- 6. Auvora Shimmer Pad ---
            if (padType == "ShimmerPad")
            {
                float[] detunes = { -11f, 0f, 11f, 1200f - 6f, 1200f + 6f };
                float[] weights = { 0.40f, 0.55f, 0.40f, 0.16f, 0.16f };
                float[] ph = new float[5];
                float[] dus = new float[5];
                for (int i = 0; i < 5; i++)
                {
                    ph[i] = (float)rng.NextDouble();
                    dus[i] = MidiToFreq(midi, detunes[i]) / MixSampleRate;
                }
                var svf = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.18f, 0.35f, 0.80f, 0.45f);

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        svf.Set(1150f + 750f * (0.5f + 0.5f * MathF.Sin(MathF.Tau * 0.25f * t)), 1.25f);
                    }

                    float sum = 0f;
                    for (int i = 0; i < 5; i++)
                    {
                        float osc = i < 3 ? SawBlep(ph[i], dus[i]) : MathF.Sin(MathF.Tau * ph[i]);
                        sum += osc * weights[i];
                        ph[i] += dus[i]; if (ph[i] >= 1f) ph[i] -= 1f;
                    }

                    if (idx >= 0)
                    {
                        float s = svf.ProcessLow(sum) * env * 0.24f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                }
                return;
            }

            // --- House organ stab (M1-style): percussive additive organ with key click and a little drive ---
            if (padType == "OrganStab")
            {
                float[] ratios = { 1f, 2f, 3f, 4f, 6f, 8f };
                float[] weights = { 1.0f, 0.72f, 0.42f, 0.50f, 0.22f, 0.16f };
                float[] ph = new float[ratios.Length];
                for (int i = 0; i < ph.Length; i++) ph[i] = (float)rng.NextDouble();
                var adsr = new FastAdsr(durationSec, 0.002f, 0.16f, 0.22f, 0.07f);
                var tone = new SvfFilter(); tone.Set(2600f + vel * 1400f, 0.8f);
                float clickEnv = 0.35f, clickDec = MathF.Exp(-1f / (0.0015f * MixSampleRate));
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    float sum = 0f;
                    for (int i = 0; i < ratios.Length; i++)
                    {
                        float fr = f0 * ratios[i];
                        if (fr > 12000f) break;
                        sum += weights[i] * MathF.Sin(MathF.Tau * ph[i]);
                        ph[i] += fr / MixSampleRate; if (ph[i] >= 1f) ph[i] -= 1f;
                    }
                    float click = WhiteNoise(rng) * clickEnv; clickEnv *= clickDec;
                    if (idx >= 0)
                    {
                        float s = MathF.Tanh(tone.ProcessLow(sum * 0.36f + click) * 1.4f) * env * 0.24f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                }
                return;
            }

            // --- Prog pluck: two detuned saws + sub-octave square, velocity-scaled filter snap ---
            if (padType == "ProgPluck")
            {
                float duA = MidiToFreq(midi, -8f) / MixSampleRate, duB = MidiToFreq(midi, 8f) / MixSampleRate, duS = f0 * 0.5f / MixSampleRate;
                float ua = (float)rng.NextDouble(), ub = (float)rng.NextDouble(), us = 0f;
                var fl = new SvfFilter(); var fr = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.002f, 0.22f, 0.08f, 0.12f);
                float peak = 2200f + 3200f * vel;
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    if ((k & 15) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float fc = 380f + peak * MathF.Exp(-t / 0.075f);
                        fl.Set(fc, 1.5f); fr.Set(fc * 1.04f, 1.5f);
                    }
                    float a = SawBlep(ua, duA), b = SawBlep(ub, duB), sq = PulseBlep(us, duS, 0.5f) * 0.22f;
                    if (idx >= 0)
                    {
                        mixL[idx] += fl.ProcessLow(a * 0.62f + b * 0.38f + sq) * env * 0.26f * gL;
                        mixR[idx] += fr.ProcessLow(a * 0.38f + b * 0.62f + sq) * env * 0.26f * gR;
                    }
                    ua += duA; if (ua >= 1f) ua -= 1f;
                    ub += duB; if (ub >= 1f) ub -= 1f;
                    us += duS; if (us >= 1f) us -= 1f;
                }
                return;
            }

            // --- Vocal chop: saw source through two vowel formants, pitch scoop in and late vibrato ---
            if (padType == "VoxChop")
            {
                (float f1, float f2)[] vowels = { (800f, 1180f), (530f, 1840f), (500f, 900f), (650f, 1080f) }; // ah, eh, oh, aw
                var vw = vowels[rng.Next(vowels.Length)];
                float formantShift = Math.Clamp(MathF.Pow(2f, (midi - 64) / 48f), 0.85f, 1.2f);
                var b1 = new SvfFilter(); b1.Set(vw.f1 * formantShift, 4.0f);
                var b2 = new SvfFilter(); b2.Set(vw.f2 * formantShift, 5.0f);
                var air = new SvfFilter(); air.Set(3200f, 0.7f);
                float duBase = f0 / MixSampleRate, vxU = (float)rng.NextDouble(), vxU2 = (float)rng.NextDouble();
                var adsr = new FastAdsr(durationSec, 0.006f, 0.18f, 0.62f, 0.09f);
                float vxDu = duBase;
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float cents = -45f * MathF.Exp(-t / 0.028f)
                                    + (t > 0.14f ? 11f * MathF.Sin(MathF.Tau * 5.3f * (t - 0.14f)) * Math.Min(1f, (t - 0.14f) / 0.12f) : 0f);
                        vxDu = duBase * MathF.Pow(2f, cents / 1200f);
                    }
                    float src = SawBlep(vxU, vxDu) * 0.7f + SawBlep(vxU2, vxDu * 1.004f) * 0.3f;
                    float breath = air.ProcessHigh(WhiteNoise(rng)) * 0.05f;
                    if (idx >= 0)
                    {
                        float s = (b1.ProcessBand(src) * 0.9f + b2.ProcessBand(src) * 0.55f + breath) * env * 0.30f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                    vxU += vxDu; if (vxU >= 1f) vxU -= 1f;
                    vxU2 += vxDu * 1.004f; if (vxU2 >= 1f) vxU2 -= 1f;
                }
                return;
            }

            // --- Multi-Oscillator Saw Voices (Supersaw, SynthBrass, PluckChords, DarkPad) ---
            if (padType is "Supersaw" or "SynthBrass" or "PluckChords" or "DarkPad")
            {
                float[] detunes = padType == "Supersaw" ? new[] { -24f, -14f, -6f, 0f, 6f, 14f, 24f }
                                : padType == "SynthBrass" ? new[] { -11f, -3f, 4f, 12f }
                                : new[] { -10f, 0f, 10f };
                float[] phases = new float[detunes.Length];
                float[] dus = new float[detunes.Length];
                for (int v = 0; v < detunes.Length; v++)
                {
                    phases[v] = (float)rng.NextDouble();
                    dus[v] = MidiToFreq(midi, detunes[v]) / MixSampleRate;
                }

                var svf = new SvfFilter();
                var svfR = new SvfFilter();
                float norm = 1f / MathF.Sqrt(detunes.Length);
                bool wideSaw = padType == "Supersaw";
                float[] voicePanL = new float[detunes.Length], voicePanR = new float[detunes.Length];
                for (int v = 0; v < detunes.Length; v++)
                {
                    float vp = wideSaw ? (v - (detunes.Length - 1) / 2f) / ((detunes.Length - 1) / 2f) * 0.85f : 0f;
                    if (wideSaw && v % 2 == 1) vp = -vp;
                    voicePanL[v] = MathF.Cos((vp + 1f) * MathF.PI * 0.25f) * 1.414f;
                    voicePanR[v] = MathF.Sin((vp + 1f) * MathF.PI * 0.25f) * 1.414f;
                }

                var adsr = padType switch
                {
                    "PluckChords" => new FastAdsr(durationSec, 0.005f, 0.16f, 0.22f, release),
                    "SynthBrass"  => new FastAdsr(durationSec, 0.032f, 0.22f, 0.72f, release),
                    "DarkPad"     => new FastAdsr(durationSec, 0.160f, 0.30f, 0.78f, release),
                    _             => new FastAdsr(durationSec, 0.045f, 0.25f, 0.72f, release)
                };
                float voiceScale = padType == "PluckChords" ? 0.30f : wideSaw ? 0.13f : 0.23f;
                float[] baseDus = (float[])dus.Clone();
                float[] driftRate = new float[detunes.Length], driftPh = new float[detunes.Length];
                for (int v = 0; v < detunes.Length; v++)
                {
                    driftRate[v] = 0.15f + (float)rng.NextDouble() * 0.35f;
                    driftPh[v] = (float)rng.NextDouble() * MathF.Tau;
                }

                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);

                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        for (int v = 0; v < detunes.Length; v++)
                            dus[v] = baseDus[v] * (1f + 0.0017f * MathF.Sin(driftPh[v] + MathF.Tau * driftRate[v] * t)); // ~3 cents
                        if (wideSaw)
                        {
                            float fc = 1700f + 2600f * MathF.Exp(-t / 0.12f);
                            svf.Set(fc, 1.2f);
                            svfR.Set(fc * 1.03f, 1.2f);
                        }
                        else if (padType == "SynthBrass")
                        {
                            float rise = Math.Clamp(t / 0.065f, 0f, 1f);
                            float fc = 360f + rise * (950f + 1500f * MathF.Exp(-Math.Max(0f, t - 0.065f) / 0.22f));
                            svf.Set(fc, 2.3f);
                        }
                        else if (padType == "PluckChords")
                        {
                            svf.Set(300f + 3300f * MathF.Exp(-t / 0.085f), 2.0f);
                        }
                        else
                        {
                            svf.Set(580f + 460f * (0.5f + 0.5f * MathF.Sin(MathF.Tau * 0.35f * t)), 1.7f);
                        }
                    }

                    float sumL = 0f, sumR = 0f;
                    for (int v = 0; v < detunes.Length; v++)
                    {
                        float o = SawBlep(phases[v], dus[v]);
                        sumL += o * voicePanL[v];
                        sumR += o * voicePanR[v];
                        phases[v] += dus[v];
                        if (phases[v] >= 1f) phases[v] -= 1f;
                    }

                    if (idx >= 0)
                    {
                        float lvl = env * voiceScale;
                        if (wideSaw)
                        {
                            mixL[idx] += svf.ProcessLow(sumL * norm) * lvl * gL;
                            mixR[idx] += svfR.ProcessLow(sumR * norm) * lvl * gR;
                        }
                        else
                        {
                            float s = svf.ProcessLow((sumL + sumR) * 0.5f * norm) * lvl;
                            mixL[idx] += s * gL;
                            mixR[idx] += s * gR;
                        }
                    }
                }
                return;
            }

            // --- Glass bell: DX-style FM bell with a long decaying modulator index and a shimmer partial ---
            if (padType == "GlassBell")
            {
                // Whole-number ratios (1:4 FM, octave shimmer) so every partial sits on the harmonic series: the old
                // 3.5x / 2.76x partials were inharmonic and beat against each other when stacked as chords.
                // Softer index and a 4 ms attack take the edge off the strike.
                float duC = f0 / MixSampleRate, duM = f0 * 4f / MixSampleRate, duS = f0 * 2f / MixSampleRate;
                float uC = 0f, uM = 0f, uS = 0f;
                var adsr = new FastAdsr(durationSec, 0.004f, 0.85f, 0.12f, 0.55f);
                float gbModIdx = 1.0f + vel * 0.7f;
                float gbModDec = MathF.Exp(-1f / (0.22f * MixSampleRate));
                float shimEnv = 0.07f + vel * 0.04f, shimDec = MathF.Exp(-1f / (0.45f * MixSampleRate));
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    if (k > fadeStart) env *= Math.Max(0f, (fadeEnd - k) / 440f);
                    float body = MathF.Sin(MathF.Tau * uC + gbModIdx * MathF.Sin(MathF.Tau * uM));
                    float shim = MathF.Sin(MathF.Tau * uS) * shimEnv;
                    gbModIdx *= gbModDec; shimEnv *= shimDec;
                    if (idx >= 0)
                    {
                        float s = MathF.Tanh((body + shim) * 1.05f) * 0.19f * env;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                    uC += duC; if (uC >= 1f) uC -= 1f;
                    uM += duM; if (uM >= 1f) uM -= 1f;
                    uS += duS; if (uS >= 1f) uS -= 1f;
                }
                return;
            }

            // --- String ensemble: detuned saw section with slow attack, shared vibrato and a warm lowpass ---
            if (padType == "StringEnsemble")
            {
                float[] detunes = { -8f, -3f, 3f, 8f };
                float[] ph = new float[detunes.Length];
                float[] dus = new float[detunes.Length];
                for (int v = 0; v < detunes.Length; v++)
                {
                    ph[v] = (float)rng.NextDouble();
                    dus[v] = MidiToFreq(midi, detunes[v]) / MixSampleRate;
                }
                var svf = new SvfFilter();
                var adsr = new FastAdsr(durationSec, 0.14f, 0.30f, 0.82f, 0.40f);
                float vibPh = (float)rng.NextDouble() * MathF.Tau;
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    if (k > fadeStart) env *= Math.Max(0f, (fadeEnd - k) / 440f);
                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float vib = 1f + 0.0035f * MathF.Sin(vibPh + MathF.Tau * 5.2f * t) * Math.Min(1f, t / 0.35f);
                        for (int v = 0; v < detunes.Length; v++) dus[v] = MidiToFreq(midi, detunes[v]) / MixSampleRate * vib;
                        svf.Set(2100f + 500f * MathF.Sin(MathF.Tau * 0.18f * t), 0.8f);
                    }
                    float sum = 0f;
                    for (int v = 0; v < detunes.Length; v++)
                    {
                        sum += SawBlep(ph[v], dus[v]);
                        ph[v] += dus[v]; if (ph[v] >= 1f) ph[v] -= 1f;
                    }
                    if (idx >= 0)
                    {
                        float s = svf.ProcessLow(sum * 0.25f) * env * 0.30f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                }
                return;
            }

            // --- Choir "aah": detuned saws through two vowel formants with a slow swell ---
            if (padType == "ChoirAah")
            {
                float duA = MidiToFreq(midi, -6f) / MixSampleRate, duB = f0 / MixSampleRate, duC = MidiToFreq(midi, 6f) / MixSampleRate;
                float uA = (float)rng.NextDouble(), uB = (float)rng.NextDouble(), uC = (float)rng.NextDouble();
                var f1 = new SvfFilter(); f1.Set(720f, 5.0f);   // "ah" formants
                var f2 = new SvfFilter(); f2.Set(1180f, 6.0f);
                var air = new SvfFilter(); air.Set(2800f, 0.7f);
                var adsr = new FastAdsr(durationSec, 0.22f, 0.35f, 0.80f, 0.45f);
                float vibPh = (float)rng.NextDouble() * MathF.Tau;
                float vib = 1f;
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    if (k > fadeStart) env *= Math.Max(0f, (fadeEnd - k) / 440f);
                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        vib = 1f + 0.004f * MathF.Sin(vibPh + MathF.Tau * 4.8f * t) * Math.Min(1f, t / 0.5f);
                    }
                    float src = SawBlep(uA, duA * vib) * 0.4f + SawBlep(uB, duB * vib) * 0.4f + SawBlep(uC, duC * vib) * 0.4f;
                    float breath = air.ProcessHigh(WhiteNoise(rng)) * 0.03f;
                    if (idx >= 0)
                    {
                        float s = (f1.ProcessBand(src) * 0.85f + f2.ProcessBand(src) * 0.5f + breath) * env * 0.34f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                    uA += duA * vib; if (uA >= 1f) uA -= 1f;
                    uB += duB * vib; if (uB >= 1f) uB -= 1f;
                    uC += duC * vib; if (uC >= 1f) uC -= 1f;
                }
                return;
            }

            // --- Steel pan: FM with a 2:1 ratio, a bright ping attack and a slight pitch bend up ---
            if (padType == "SteelDrum")
            {
                // Steel pan: each note area is tuned so its first three modes sit on the fundamental, octave and
                // twelfth. A rubber mallet gives a soft thump, the fundamental "blooms" a few ms after the strike,
                // the upper modes die first, and notes longer than about half a second are rolled (rapid restrikes)
                // the way panists sustain a note.
                float[] pr = { 1f, 2.0f, 3.0f };
                float[] pa = { 1f, 0.50f + 0.15f * vel, 0.16f + 0.10f * vel };
                float[] pt = { 0.95f, 0.55f, 0.30f };
                float[] pDet = { 0f, 1.8f, -2.5f };       // cents: slight mistuning gives the pan its shimmer
                float[] ph = new float[3], sdDu = new float[3], amp = new float[3], dec = new float[3];
                int np = 0;
                for (int i = 0; i < 3; i++)
                {
                    float fr = f0 * pr[i] * MathF.Pow(2f, pDet[i] / 1200f);
                    if (fr > 12000f) continue;
                    pr[np] = pr[i]; pa[np] = pa[i];
                    sdDu[np] = fr / MixSampleRate; dec[np] = MathF.Exp(-1f / (pt[i] * MixSampleRate));
                    ph[np] = (float)rng.NextDouble() * 0.1f;
                    np++;
                }
                int noteSamples = (int)(durationSec * MixSampleRate);
                bool roll = durationSec > 0.55f;
                int rollStep = (int)(MixSampleRate / (13.5f + (float)rng.NextDouble() * 2f));
                int nextStrike = 0;
                int strikeNo = 0;
                var thumpLp = new SvfFilter(); thumpLp.Set(Math.Min(4000f, f0 * 4f), 0.7f);
                float thump = 0f;
                float bloom = 0f, bloomCoef = 1f - MathF.Exp(-1f / (0.012f * MixSampleRate));
                float bend = 1f;
                float relEnv = 1f, relCoef = MathF.Exp(-1f / (0.10f * MixSampleRate));
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    if (k == nextStrike && (k < noteSamples || strikeNo == 0))
                    {
                        float sv = strikeNo == 0 ? 1f : 0.42f + 0.14f * (strikeNo & 1) + 0.06f * (float)rng.NextDouble();
                        for (int i = 0; i < np; i++) amp[i] = Math.Max(amp[i], pa[i] * sv * (i == 0 ? 0.6f : 1f));
                        thump = Math.Max(thump, 0.35f * sv);
                        strikeNo++;
                        nextStrike = roll ? k + rollStep + rng.Next(-rollStep / 10, rollStep / 10 + 1) : int.MaxValue;
                        if (roll && nextStrike < (int)(0.30f * MixSampleRate)) nextStrike = (int)(0.30f * MixSampleRate);
                    }
                    if ((k & 15) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        bend = MathF.Pow(2f, 12f * MathF.Exp(-t / 0.018f) / 1200f);
                    }
                    bloom += bloomCoef * (1f - bloom);
                    float sum = 0f;
                    for (int i = 0; i < np; i++)
                    {
                        float g = amp[i] * (i == 0 ? 0.55f + 0.45f * bloom : 1f);
                        sum += MathF.Sin(MathF.Tau * ph[i]) * g;
                        amp[i] *= dec[i];
                        ph[i] += sdDu[i] * bend; if (ph[i] >= 1f) ph[i] -= 1f;
                    }
                    float th = 0f;
                    if (thump > 1e-4f) { th = thumpLp.ProcessLow(WhiteNoise(rng)) * thump; thump *= 0.9965f; }
                    if (k >= noteSamples) relEnv *= relCoef;
                    if (idx >= 0)
                    {
                        float s = MathF.Tanh((sum + th) * 0.9f) * 0.30f * relEnv * Tail(k);
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                }
                return;
            }

            // --- Kalimba: soft thumb piano, fundamental plus a fast-decaying 5.4x tine partial ---
            if (padType == "Kalimba")
            {
                float duC = f0 / MixSampleRate, duT = f0 * 5.4f / MixSampleRate;
                float uC = 0f, uT = 0f;
                var adsr = new FastAdsr(durationSec, 0.004f, 0.55f, 0.10f, 0.20f);
                float kbTineEnv = 0.16f + vel * 0.08f, kbTineDec = MathF.Exp(-1f / (0.035f * MixSampleRate));
                float clickEnv = 0.10f, clickDec = MathF.Exp(-1f / (0.003f * MixSampleRate));
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    float body = MathF.Sin(MathF.Tau * uC);
                    float tine = MathF.Sin(MathF.Tau * uT) * kbTineEnv;
                    float click = WhiteNoise(rng) * clickEnv; clickEnv *= clickDec;
                    kbTineEnv *= kbTineDec;
                    if (idx >= 0)
                    {
                        float s = (body * 0.8f + tine + click) * env * 0.30f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                    uC += duC; if (uC >= 1f) uC -= 1f;
                    uT += duT; if (uT >= 1f) uT -= 1f;
                }
                return;
            }

            // --- Music box / celesta: sine fundamental with staggered inharmonic partial decays ---
            if (padType == "MusicBox")
            {
                float[] ratios = { 1f, 2.0f, 4.2f, 6.8f };
                float[] decays = { 0.9f, 0.35f, 0.14f, 0.07f };
                float[] weights = { 1.0f, 0.34f, 0.16f, 0.08f };
                float[] ph = new float[4];
                float[] dus = new float[4];
                float[] envs = new float[4];
                float[] decs = new float[4];
                for (int i = 0; i < 4; i++)
                {
                    ph[i] = 0f;
                    dus[i] = f0 * ratios[i] / MixSampleRate;
                    envs[i] = weights[i];
                    decs[i] = MathF.Exp(-1f / (decays[i] * MixSampleRate));
                }
                var adsr = new FastAdsr(durationSec, 0.002f, 1.1f, 0.06f, 0.30f);
                float hammerEnv = 0.12f, hammerDec = MathF.Exp(-1f / (0.004f * MixSampleRate));
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float env = adsr.Next(k);
                    float sum = 0f;
                    for (int i = 0; i < 4; i++)
                    {
                        if (f0 * ratios[i] > 12000f) continue;
                        sum += MathF.Sin(MathF.Tau * ph[i]) * envs[i];
                        envs[i] *= decs[i];
                        ph[i] += dus[i]; if (ph[i] >= 1f) ph[i] -= 1f;
                    }
                    float hammer = WhiteNoise(rng) * hammerEnv; hammerEnv *= hammerDec;
                    if (idx >= 0)
                    {
                        float s = (sum * 0.6f + hammer) * env * 0.30f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                }
                return;
            }

            // --- Pizzicato strings: bright, short Karplus-Strong pluck with a woody body ---
            if (padType == "PizzStrings")
            {
                float period = MixSampleRate / f0;
                int bufLen = (int)MathF.Ceiling(period) + 4;
                float[] ring = new float[bufLen];
                float excLp = 0f, mean = 0f;
                float bright = 0.45f + vel * 0.25f;
                for (int i = 0; i < bufLen; i++)
                {
                    float w = (float)(rng.NextDouble() * 2.0 - 1.0);
                    excLp += bright * (w - excLp);
                    ring[i] = excLp;
                    mean += excLp;
                }
                mean /= bufLen;
                for (int i = 0; i < bufLen; i++) ring[i] -= mean;

                float rho = MathF.Pow(0.001f, 1f / Math.Max(1f, f0 * 1.1f)); // short sustain
                int wr = 0;
                float lp = 0f;
                var body = new SvfFilter(); body.Set(1800f, 1.1f);
                int noteSamples = (int)(durationSec * MixSampleRate);
                float relEnv = 1f, relCoef = MathF.Exp(-1f / (0.05f * MixSampleRate));
                for (int k = 0; k < count; k++)
                {
                    int idx = startIdx + k;
                    if (idx >= mixL.Length) break;
                    float rPos = wr - period;
                    if (rPos < 0f) rPos += bufLen;
                    int i0 = (int)rPos % bufLen;
                    int i1 = (i0 + 1) % bufLen;
                    float frac = rPos - (int)rPos;
                    float delayed = ring[i0] * (1f - frac) + ring[i1] * frac;
                    lp += 0.55f * (delayed - lp);
                    ring[wr] = lp * rho;
                    wr = (wr + 1 == bufLen) ? 0 : wr + 1;
                    if (k >= noteSamples) relEnv *= relCoef;
                    if (idx >= 0)
                    {
                        float s = body.ProcessLow(delayed) * relEnv * 0.36f;
                        mixL[idx] += s * gL;
                        mixR[idx] += s * gR;
                    }
                }
                return;
            }

            // --- Single-Carrier FM / Tape / Marimba / Chip Voices ---
            float du = f0 / MixSampleRate;
            float u = 0f;
            float wowPhase = (float)(rng.NextDouble() * MathF.Tau);
            var svfSingle = new SvfFilter();
            svfSingle.Set(padType == "TapeKeys" ? 1350f : padType == "WarmPad" ? 1500f : 3200f, 0.9f);

            var singleAdsr = padType switch
            {
                "TapeKeys" => new FastAdsr(durationSec, 0.018f, 0.50f, 0.58f, release),
                "Marimba"  => new FastAdsr(durationSec, 0.002f, 0.22f, 0.04f, 0.09f),
                "FMKeys"   => new FastAdsr(durationSec, 0.004f, 0.26f, 0.24f, release),
                "ChipArp"  => new FastAdsr(durationSec, 0.003f, 0.09f, 0.36f, release),
                _          => new FastAdsr(durationSec, 0.15f,  0.32f, 0.78f, release)
            };

            float modIdx = padType == "Marimba" ? 2.6f : 2.5f;
            float modDec = MathF.Exp(-1f / ((padType == "Marimba" ? 0.030f : 0.13f) * MixSampleRate));
            float curDu = du;

            for (int k = 0; k < count; k++)
            {
                int idx = startIdx + k;
                if (idx >= mixL.Length) break;
                float env = singleAdsr.Next(k);

                if (padType == "TapeKeys")
                {
                    if ((k & 31) == 0)
                    {
                        float t = k / (float)MixSampleRate;
                        float driftCents = MathF.Sin(wowPhase + MathF.Tau * 0.75f * t) * 8.5f
                                         + MathF.Sin(MathF.Tau * 5.4f * t) * 1.8f;
                        curDu = du * (1f + driftCents * 0.0005776f);
                    }
                    float tri = 4f * MathF.Abs(u - 0.5f) - 1f;
                    float raw = MathF.Sin(MathF.Tau * u) * 0.62f + tri * 0.38f;
                    if (idx >= 0)
                    {
                        float sT = MathF.Tanh(svfSingle.ProcessLow(raw) * 1.25f) * 0.28f * env;
                        mixL[idx] += sT * gL;
                        mixR[idx] += sT * gR;
                    }
                    u += curDu; if (u >= 1f) u -= 1f;
                    continue;
                }

                float osc;
                if (padType == "Marimba")
                {
                    osc = MathF.Sin(MathF.Tau * u + modIdx * MathF.Sin(MathF.Tau * 4f * u)) * 0.34f;
                    modIdx *= modDec;
                }
                else if (padType == "FMKeys")
                {
                    osc = MathF.Sin(MathF.Tau * u + modIdx * MathF.Sin(MathF.Tau * 3f * u)) * 0.30f;
                    modIdx *= modDec;
                }
                else if (padType == "ChipArp")
                {
                    osc = PulseBlep(u, du, 0.25f) * 0.20f;
                }
                else // WarmPad
                {
                    float raw = MathF.Sin(MathF.Tau * u) * 0.65f
                              + (4f * MathF.Abs(u - 0.5f) - 1f) * 0.25f
                              + MathF.Sin(MathF.Tau * 1.5f * u) * 0.10f;
                    osc = svfSingle.ProcessLow(raw) * 0.30f;
                }

                if (idx >= 0)
                {
                    float s = osc * env;
                    mixL[idx] += s * gL;
                    mixR[idx] += s * gR;
                }

                u += du;
                if (u >= 1f) u -= 1f;
            }
        }

#if DEV_TOOLS
        static Music auditionMusic;
        static bool auditionActive;
        static int auditionBars = 4;
        static int auditionLastRatedDelta;
        static string auditionStatusText = "Ready";

        static void PauseMenuMusicForAudition()
        {
            if (hasMenuMusic && Raylib.IsMusicStreamPlaying(menuMusic))
                Raylib.PauseMusicStream(menuMusic);
        }

        static void ResumeMenuMusicAfterAudition()
        {
            if (hasMenuMusic && InMenus && !auditionActive)
                Raylib.ResumeMusicStream(menuMusic);
        }

        static void StopAuditionLoop()
        {
            if (auditionActive && auditionMusic.FrameCount > 0)
            {
                if (Raylib.IsMusicStreamPlaying(auditionMusic)) Raylib.StopMusicStream(auditionMusic);
                Raylib.UnloadMusicStream(auditionMusic);
            }
            auditionMusic = default;
            auditionActive = false;
            ResumeMenuMusicAfterAudition();
        }

        static void GenerateAndPlayAuditionLoop(PracticeSkill skill, int bpm, int bars, bool randomKey)
        {
            StopAuditionLoop();

            int keySig = PickDrillKeySignature(skill, randomKey);
            activeArrangement = CreateDrillArrangement(skill, bpm, keySig);
            practiceRatingThisRun = 0;
            auditionLastRatedDelta = 0;

            string? wavPath = BakePracticeBackingTrack(activeArrangement, bars, leadInSec: 0f, fileName: "practice_audition.wav");
            if (!string.IsNullOrEmpty(wavPath) && File.Exists(wavPath))
            {
                auditionMusic = Raylib.LoadMusicStream(wavPath);
                auditionMusic.Looping = true;
                if (auditionMusic.FrameCount > 0)
                {
                    Raylib.SetMusicVolume(auditionMusic, masterVolume);
                    Raylib.PlayMusicStream(auditionMusic);
                    auditionActive = true;
                    PauseMenuMusicForAudition();
                    auditionStatusText = $"Looping {bars} bars @ {bpm} BPM (b{activeArrangement.TempoBand})";
                    return;
                }
            }

            auditionStatusText = "Could not bake audition WAV";
        }

        static void UpdateAuditionLoop()
        {
            if (!auditionActive || auditionMusic.FrameCount == 0) return;
            Raylib.SetMusicVolume(auditionMusic, masterVolume);
            Raylib.UpdateMusicStream(auditionMusic);
        }

        static string ArmScoreSummary(string key)
        {
            var arm = GetArm(key);
            float mean = arm.Alpha / Math.Max(0.01f, arm.Alpha + arm.Beta);
            return $"{mean:0.00} ({arm.Alpha:0.0}/{arm.Beta:0.0})";
        }
        /// <summary>
        /// DEV: --melody-test &lt;skillId|all&gt; [runs] [bars] [bpm]  generates drills (no audio) and prints the melody
        /// plus range coverage, interval mix, repetition and harmony statistics.
        /// </summary>
        static bool RunMelodyTestCli(string[] args)
        {
            int i = Array.IndexOf(args, "--melody-test");
            if (i < 0) return false;
            string id = i + 1 < args.Length ? args[i + 1] : "all";
            int runs = i + 2 < args.Length && int.TryParse(args[i + 2], out int r) ? r : 3;
            int bars = i + 3 < args.Length && int.TryParse(args[i + 3], out int br) ? br : 8;
            int bpmArg = i + 4 < args.Length && int.TryParse(args[i + 4], out int bp) ? bp : 0;
            bool verbose = args.Contains("--verbose");

            string Name(int m) => new[] { "C", "C#", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B" }[m % 12] + (m / 12 - 1);
            string Dur(long d) => d switch { 1920 => "w", 1440 => "h.", 960 => "h", 720 => "q.", 480 => "q", 240 => "e", _ => d + "t" };

            var skills = id == "all" ? PracticeSkills.ToList() : PracticeSkills.Where(s => s.Id == id).ToList();
            foreach (var skill in skills)
            {
                double covSum = 0, stepPct = 0, skipPct = 0, leapPct = 0, repPct = 0, distinctPhr = 0, ctStrong = 0, topShare = 0;
                int clashTotal = 0, accTotal = 0, runsDone = 0, lmStrong = 0, lmTotal = 0, fullSpan = 0;
                for (int k = 0; k < runs; k++)
                {
                    int bpm = bpmArg > 0 ? bpmArg : skill.DefaultBpm;
                    int keySig = PickDrillKeySignature(skill, false);
                    var arr = CreateDrillArrangement(skill, bpm, keySig, bars);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var midi = GeneratePracticeMidi(skill, bpm, bars, keySig, arr);
                    long genMs = sw.ElapsedMilliseconds;
                    long tpq = ((TicksPerQuarterNoteTimeDivision)midi.TimeDivision).TicksPerQuarterNote;
                    var all = midi.GetNotes().ToList();
                    var mel = all.Where(n => (int)n.Channel is 0 or 3).GroupBy(n => n.Time)
                                 .Select(g => g.OrderByDescending(n => (int)n.NoteNumber).First()).OrderBy(n => n.Time).ToList();
                    if (mel.Count == 0) { Console.WriteLine($"{skill.Id}: chord drill (no melody)"); break; }
                    runsDone++;
                    var scale = BuildDiatonicScale(keySig, skill.MinPitch, skill.MaxPitch);
                    var used = all.Where(n => (int)n.Channel is 0 or 3).Select(n => (int)n.NoteNumber).Distinct().ToList();
                    covSum += used.Count(scale.Contains) / (double)scale.Count;
                    if (used.Contains(scale.Min()) && used.Contains(scale.Max())) fullSpan++;
                    int st = 0, sk = 0, lp = 0, rp = 0;
                    for (int n = 1; n < mel.Count; n++)
                    {
                        int a = scale.IndexOf(mel[n - 1].NoteNumber), b = scale.IndexOf(mel[n].NoteNumber);
                        int d = a >= 0 && b >= 0 ? Math.Abs(b - a) : Math.Abs(mel[n].NoteNumber - mel[n - 1].NoteNumber) <= 2 ? 1 : 2;
                        if (d == 0) rp++; else if (d == 1) st++; else if (d == 2) sk++; else lp++;
                    }
                    int mv = Math.Max(1, mel.Count - 1);
                    stepPct += st * 100.0 / mv; skipPct += sk * 100.0 / mv; leapPct += lp * 100.0 / mv; repPct += rp * 100.0 / mv;
                    var phr = mel.GroupBy(n => n.Time / (tpq * 8)).Select(g => string.Join(",", g.Select(n => $"{n.Time % (tpq * 8)}:{n.NoteNumber}"))).ToList();
                    distinctPhr += phr.Distinct().Count() / (double)Math.Max(1, phr.Count);
                    topShare += mel.GroupBy(n => (int)n.NoteNumber).Max(g => g.Count()) / (double)mel.Count;
                    int strong = 0, sct = 0;
                    foreach (var n in mel)
                    {
                        int bar = (int)(n.Time / (tpq * 4)); double beat = (n.Time % (tpq * 4)) / (double)tpq;
                        var pcs = arr.ChordPitchClassesAt(bar, beat);
                        int pc = n.NoteNumber % 12;
                        bool ct = pcs.Contains(pc);
                        if (!ct && pcs.Any(c => (pc - c + 12) % 12 is 1 or 11) && (n.Time % tpq == 0 || n.Length >= tpq)) clashTotal++;
                        if (n.Time % (tpq * 2) == 0) { strong++; if (ct) sct++; }
                        if (!scale.Contains(n.NoteNumber) && !BuildDiatonicScale(keySig, 0, 127).Contains(n.NoteNumber)) accTotal++;
                        if (skill.Pattern == PracticePattern.Landmarks && (int)n.NoteNumber is 60 or 67 or 72)
                        { lmTotal++; if (n.Time % (tpq * 2) == 0 || n.Length >= tpq * 2) lmStrong++; }
                    }
                    ctStrong += sct * 100.0 / Math.Max(1, strong);

                    if (k == 0 || verbose)
                    {
                        Console.WriteLine($"--- {skill.Id} key {keySig} {bpm}bpm | {arr.Groove.Id} | {arr.Progression.Name} | form: {arr.FormName} | {mel.Count} notes, {genMs} ms");
                        var sb = new StringBuilder("    ");
                        int lastBar = 0;
                        foreach (var n in mel)
                        {
                            int bar = (int)(n.Time / (tpq * 4));
                            if (bar != lastBar) { sb.Append(bar % 4 == 0 ? "\n    " : "| "); lastBar = bar; }
                            long off = n.Time % (tpq * 4);
                            sb.Append(Name(n.NoteNumber)).Append(Dur(n.Length * 480 / tpq));
                            if (off % tpq != 0) sb.Append('~');
                            sb.Append(' ');
                        }
                        Console.WriteLine(sb.ToString());
                    }
                }
                if (runsDone == 0) continue;
                double R = runsDone;
                Console.WriteLine($"=== {skill.Id}: range coverage {covSum / R * 100:0}% (full span {fullSpan}/{runsDone}), steps {stepPct / R:0}% skips {skipPct / R:0}% leaps {leapPct / R:0}% repeats {repPct / R:0}%, " +
                                  $"distinct 2-bar phrases {distinctPhr / R * 100:0}%, top-note share {topShare / R * 100:0}%, strong-beat chord tones {ctStrong / R:0}%, clashes {clashTotal}" +
                                  (accTotal > 0 ? $", accidentals {accTotal / R:0.0}/drill" : "") +
                                  (lmTotal > 0 ? $", landmarks {lmTotal / R:0.0}/drill ({lmStrong * 100 / Math.Max(1, lmTotal)}% on strong beats)" : ""));
            }
            return true;
        }

        /// <summary>
        /// DEV: --bake-practice &lt;skillId|all&gt; &lt;bpm&gt; &lt;bars&gt; [runs]  renders drills + backing WAVs without a window
        /// and prints how well the generated notes fit the chords.
        /// </summary>
        static bool RunPracticeBakeCli(string[] args)
        {
            if (RunMelodyTestCli(args)) return true;
            int i = Array.IndexOf(args, "--bake-practice");
            if (i < 0) return false;
            string id = i + 1 < args.Length ? args[i + 1] : "all";
            int bpm = i + 2 < args.Length && int.TryParse(args[i + 2], out int b) ? b : 0;
            int bars = i + 3 < args.Length && int.TryParse(args[i + 3], out int br) ? br : 8;
            int runs = i + 4 < args.Length && int.TryParse(args[i + 4], out int r) ? r : 1;

            var skills = id == "all" ? PracticeSkills.ToList() : PracticeSkills.Where(s => s.Id == id).ToList();
            int run = 0;
            foreach (var skill in skills)
            {
                for (int k = 0; k < runs; k++, run++)
                {
                    int useBpm = bpm > 0 ? bpm : skill.DefaultBpm;
                    int keySig = PickDrillKeySignature(skill, k % 2 == 1);
                    var arr = CreateDrillArrangement(skill, useBpm, keySig, bars);
                    var midi = GeneratePracticeMidi(skill, useBpm, bars, keySig, arr);
                    midi.Write(SavePath($"bake_{run}_{skill.Id}.mid"), overwriteFile: true);

                    int strong = 0, strongCt = 0, total = 0, ct = 0, clashes = 0;
                    var tempo = midi.GetTempoMap();
                    long tpq = ((TicksPerQuarterNoteTimeDivision)midi.TimeDivision).TicksPerQuarterNote;
                    foreach (var n in midi.GetNotes())
                    {
                        if ((int)n.Channel is 1 or 2) { total++; ct++; continue; } // chord zones are built from the chord itself
                        int barIdx = (int)(n.Time / (tpq * 4));
                        double beat = (n.Time % (tpq * 4)) / (double)tpq;
                        var pcs = arr.ChordPitchClassesAt(barIdx, beat);
                        int pc = n.NoteNumber % 12;
                        bool isCt = pcs.Contains(pc);
                        bool clash = !isCt && pcs.Any(c => (pc - c + 12) % 12 is 1 or 11);
                        total++; if (isCt) ct++; if (clash && (n.Time % tpq == 0 || n.Length >= tpq)) clashes++;
                        if (n.Time % (tpq * 2) == 0) { strong++; if (isCt) strongCt++; }
                    }

                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var chart = LevelLoader.LoadChart(midi, new List<string>(), detectTriplets: false);
                    string? wav = BakePracticeBackingTrack(arr, bars, chart.LeadIn, $"bake_{run}_{skill.Id}.wav");
                    long ms = sw.ElapsedMilliseconds;
                    string? loop = run == 0 ? BakePracticeBackingTrack(arr, Math.Min(bars, 8), 0f, $"bake_{run}_loop.wav") : null;

                    Console.WriteLine($"[{run}] {skill.Id} key {keySig} {useBpm}bpm | {arr.Groove.Id} / {arr.Palette.Id} ({arr.Palette.CompStyle}) | {arr.Progression.Name} | form: {arr.FormName}");
                    Console.WriteLine($"     notes {total}, chord tones {ct * 100 / Math.Max(1, total)}%, strong-beat chord tones {strongCt}/{strong}, exposed semitone clashes {clashes} | bake {ms} ms -> {Path.GetFileName(wav)}");
                }
            }
            return true;
        }
#endif
    }
}
