using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using Raylib_cs;

namespace RhythmGameUI
{
    enum PracticeCategory { Notes, Intervals, Chords, Rhythm, TwoHand }
    enum PracticeHandMode { TrebleOnly, BassOnly, GrandStaff }
    enum PracticePattern
    {
        Landmarks,
        StepwiseAndSkips,
        LedgerLines,
        BassClefBasics,
        Accidentals,
        MelodicIntervals,
        HarmonicIntervals,
        TriadZones,
        TriadInversions,
        SeventhChordZones,
        EighthNoteRhythm,
        DottedSyncopated,
        TwoHandSplit,
        GuidedReading
    }

    readonly struct PracticeSkill
    {
        public string Id { get; init; }
        public string Name { get; init; }
        public PracticeCategory Category { get; init; }
        public string Description { get; init; }
        public PracticeHandMode HandMode { get; init; }
        public PracticePattern Pattern { get; init; }
        public int MinPitch { get; init; }
        public int MaxPitch { get; init; }
        public int[] AllowedKeySigs { get; init; }
        public int[] AllowedSteps { get; init; }
        public int DefaultBpm { get; init; }
        public int MinBpm { get; init; }
        public int MaxBpm { get; init; }
        public int DefaultBars { get; init; }
        public bool ShowLowNoteGuide { get; init; }
    }

    partial class Program
    {
        // =====================================================================
        //  Scrolling drills. Keep guided rounds out of the MIDI generator and DEV bake commands.
        // =====================================================================
        static readonly PracticeSkill[] PracticeSkills =
        {
            // --- NOTES ---
            new() {
                Id = "treble_landmarks", Name = "Treble Landmarks (G & C)", Category = PracticeCategory.Notes,
                Description = "Anchor your sight-reading on Middle C, Treble G, and High C with gentle neighbouring notes.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.Landmarks,
                MinPitch = 60, MaxPitch = 72, AllowedKeySigs = new[] { 0 }, AllowedSteps = new[] { 1, 2 },
                DefaultBpm = 80, MinBpm = 50, MaxBpm = 140, DefaultBars = 8
            },
            new() {
                Id = "treble_full", Name = "Treble Full Stave", Category = PracticeCategory.Notes,
                Description = "Smooth stepwise lines and small skips spanning all five lines and four spaces (E4 to F5).",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.StepwiseAndSkips,
                MinPitch = 64, MaxPitch = 77, AllowedKeySigs = new[] { 0, 1, -1 }, AllowedSteps = new[] { 1, 2, 3 },
                DefaultBpm = 90, MinBpm = 55, MaxBpm = 160, DefaultBars = 8
            },
            new() {
                Id = "treble_ledger", Name = "Treble Ledger Lines", Category = PracticeCategory.Notes,
                Description = "Targeted reading above F5 and below E4, with the low-note guide enabled for deep pitches.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.LedgerLines,
                MinPitch = 55, MaxPitch = 84, AllowedKeySigs = new[] { 0 }, AllowedSteps = new[] { 1, 2 },
                DefaultBpm = 80, MinBpm = 50, MaxBpm = 145, DefaultBars = 8, ShowLowNoteGuide = true
            },
            new() {
                Id = "bass_basics", Name = "Bass Clef Basics", Category = PracticeCategory.Notes,
                Description = "Build fluency across the bass stave from G2 to C4, anchored around C3 and F3.",
                HandMode = PracticeHandMode.BassOnly, Pattern = PracticePattern.BassClefBasics,
                MinPitch = 43, MaxPitch = 60, AllowedKeySigs = new[] { 0, -1, 1 }, AllowedSteps = new[] { 1, 2, 3 },
                DefaultBpm = 80, MinBpm = 50, MaxBpm = 145, DefaultBars = 8
            },
            new() {
                Id = "accidentals", Name = "Accidentals & Key Sigs", Category = PracticeCategory.Notes,
                Description = "Read sharp/flat key signatures alongside chromatic sharps, flats, and courtesy naturals.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.Accidentals,
                MinPitch = 60, MaxPitch = 79, AllowedKeySigs = new[] { -4, -3, -2, -1, 1, 2, 3, 4 }, AllowedSteps = new[] { 1, 2 },
                DefaultBpm = 85, MinBpm = 50, MaxBpm = 150, DefaultBars = 8
            },

            // --- INTERVALS ---
            new() {
                Id = "steps_skips", Name = "Steps & Skips (2nds / 3rds)", Category = PracticeCategory.Intervals,
                Description = "Recognise line-to-space steps and line-to-line skips on sight without counting notes.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.MelodicIntervals,
                MinPitch = 60, MaxPitch = 79, AllowedKeySigs = new[] { 0, 1, -1 }, AllowedSteps = new[] { 1, 2 },
                DefaultBpm = 90, MinBpm = 55, MaxBpm = 160, DefaultBars = 8
            },
            new() {
                Id = "medium_leaps", Name = "Medium Leaps (4ths / 5ths)", Category = PracticeCategory.Intervals,
                Description = "Paired melodic 4ths and 5ths with brief breathing rests to build hand-span confidence.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.MelodicIntervals,
                MinPitch = 60, MaxPitch = 81, AllowedKeySigs = new[] { 0, 1, -1 }, AllowedSteps = new[] { 3, 4 },
                DefaultBpm = 85, MinBpm = 50, MaxBpm = 150, DefaultBars = 8
            },
            new() {
                Id = "wide_leaps", Name = "Wide Leaps & Octaves", Category = PracticeCategory.Intervals,
                Description = "6ths, 7ths, and full octave jumps across the stave to eliminate octave misreads.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.MelodicIntervals,
                MinPitch = 60, MaxPitch = 84, AllowedKeySigs = new[] { 0 }, AllowedSteps = new[] { 5, 6, 7 },
                DefaultBpm = 80, MinBpm = 50, MaxBpm = 145, DefaultBars = 8
            },
            new() {
                Id = "harmonic_intervals", Name = "Harmonic Intervals", Category = PracticeCategory.Intervals,
                Description = "Read and strike two simultaneous notes (3rds, 5ths, 6ths, and octaves) cleanly together, held as semibreves and minims.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.HarmonicIntervals,
                MinPitch = 60, MaxPitch = 79, AllowedKeySigs = new[] { 0, 1, -1 }, AllowedSteps = new[] { 2, 4, 5, 7 },
                DefaultBpm = 80, MinBpm = 50, MaxBpm = 140, DefaultBars = 8
            },

            // --- CHORDS ---
            new() {
                Id = "major_minor_triads", Name = "Major & Minor Triads", Category = PracticeCategory.Chords,
                Description = "Root-position major and minor triads presented as chord zones with clean release gaps.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.TriadZones,
                MinPitch = 60, MaxPitch = 76, AllowedKeySigs = new[] { 0, 1, -1 }, AllowedSteps = new[] { 0 },
                DefaultBpm = 85, MinBpm = 50, MaxBpm = 145, DefaultBars = 8
            },
            new() {
                Id = "triad_inversions", Name = "Triad Inversions", Category = PracticeCategory.Chords,
                Description = "1st and 2nd inversion triads with smooth voice-leading across the treble stave.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.TriadInversions,
                MinPitch = 60, MaxPitch = 79, AllowedKeySigs = new[] { 0, 1, -1 }, AllowedSteps = new[] { 0 },
                DefaultBpm = 80, MinBpm = 50, MaxBpm = 140, DefaultBars = 8
            },
            new() {
                Id = "seventh_chords", Name = "7th Chords", Category = PracticeCategory.Chords,
                Description = "Four-note Maj7, Min7, and Dom7 chord zones to sharpen extended chord recognition.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.SeventhChordZones,
                MinPitch = 60, MaxPitch = 79, AllowedKeySigs = new[] { 0, -1, 1 }, AllowedSteps = new[] { 0 },
                DefaultBpm = 75, MinBpm = 50, MaxBpm = 135, DefaultBars = 8
            },

            // --- RHYTHM ---
            new() {
                Id = "eighth_rhythm", Name = "Eighth-Note Patterns", Category = PracticeCategory.Rhythm,
                Description = "Beamed quaver runs and quarter-note mixes on a tight 5-note hand position.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.EighthNoteRhythm,
                MinPitch = 60, MaxPitch = 67, AllowedKeySigs = new[] { 0 }, AllowedSteps = new[] { 1, 2 },
                DefaultBpm = 90, MinBpm = 55, MaxBpm = 165, DefaultBars = 8
            },
            new() {
                Id = "dotted_syncopated", Name = "Dotted & Syncopated", Category = PracticeCategory.Rhythm,
                Description = "Dotted-quarter pairings, off-beat eighth syncopations, and barline ties on a 5-note span.",
                HandMode = PracticeHandMode.TrebleOnly, Pattern = PracticePattern.DottedSyncopated,
                MinPitch = 60, MaxPitch = 67, AllowedKeySigs = new[] { 0 }, AllowedSteps = new[] { 1, 2 },
                DefaultBpm = 85, MinBpm = 55, MaxBpm = 155, DefaultBars = 8
            },

            // --- TWO-HAND ---
            new() {
                Id = "two_hand_split", Name = "Bass Chords + Treble Line", Category = PracticeCategory.TwoHand,
                Description = "Hold left-hand bass chord zones while playing a flowing right-hand treble melody.",
                HandMode = PracticeHandMode.GrandStaff, Pattern = PracticePattern.TwoHandSplit,
                MinPitch = 48, MaxPitch = 72, AllowedKeySigs = new[] { 0, 1, -1 }, AllowedSteps = new[] { 1, 2 },
                DefaultBpm = 80, MinBpm = 50, MaxBpm = 140, DefaultBars = 8
            },
        };

        // =====================================================================
        //  Practice Runtime & UI State
        // =====================================================================
        static bool isPracticeRun;
        static PracticeSkill activePracticeSkill;
        static int activePracticeBpm = 85;
        static int activePracticeBars = 8;
        static bool practiceRandomKey;
        static string? practiceReturnStoryPath;
        static bool resultClearedRecommendation;

        static int practiceCategoryIndex;       // 0 = All, remaining tabs follow PracticeCategory
        static string practiceSelectedId = PracticeSkills[0].Id;
        static int practiceSelectedBpm = PracticeSkills[0].DefaultBpm;
        static int practiceSelectedBars = PracticeSkills[0].DefaultBars;
        static float practiceScrollY, practiceScrollTarget;
        static int practiceRecCycleIndex;
        static readonly Random practiceRng = new();

        static readonly string[] PracticeCategoryLabels = { "All", "Notes", "Intervals", "Chords", "Rhythm", "Two-Hand" };

        // ---------------- Skill Struggle & Mastery Persistence ----------------
        const string SkillStatsFile = "skill_stats.json";


        static Dictionary<string, SkillStat> skillStats = new(StringComparer.OrdinalIgnoreCase);

        // Per-run Story Mode counters (used to recommend the exact weak spot from the run just finished)
        static readonly Dictionary<string, (int attempts, float errorSum, float bpmSum)> storyRunSkills = new(StringComparer.OrdinalIgnoreCase);
        static int? lastStoryTreblePitch, lastStoryBassPitch;
        static PracticeSkill? lastRunRecommendedSkill;
        static int lastRunSuggestedBpm = 85;

        static void SaveSkillStats()
        {
            try
            {
                WriteFileAtomic(SavePath(SkillStatsFile),
                    JsonSerializer.Serialize(skillStats, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { Console.WriteLine("[Practice] Could not save skill stats: " + ex.Message); }
        }

        static SkillStat GetOrCreateSkillStat(string skillId)
        {
            if (!skillStats.TryGetValue(skillId, out var stat))
            {
                var skill = FindPracticeSkill(skillId);
                stat = new SkillStat { SuggestedBpm = skill.DefaultBpm };
                skillStats[skillId] = stat;
            }
            return stat;
        }

        static PracticeSkill FindPracticeSkill(string id)
        {
            foreach (var s in PracticeSkills)
                if (s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) return s;
            foreach (var s in GuidedSkills)
                if (s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) return s;
            return PracticeSkills[0];
        }

        static int RecommendedSkillCount() => PracticeSkills.Count(s => IsSkillRecommended(s.Id));

        static int SuggestedBpmFor(PracticeSkill skill)
        {
            if (!skillStats.TryGetValue(skill.Id, out var st) || st.SuggestedBpm <= 0f)
                return skill.DefaultBpm;
            int snapped = (int)MathF.Round(st.SuggestedBpm / 5f) * 5;
            return Math.Clamp(snapped, skill.MinBpm, skill.MaxBpm);
        }

        // =====================================================================
        //  Story Mode Struggle Tracking
        // =====================================================================
        static void ResetStoryStruggleTracking()
        {
            storyRunSkills.Clear();
            lastStoryTreblePitch = null;
            lastStoryBassPitch = null;
            lastRunRecommendedSkill = null;
            lastRunSuggestedBpm = 85;
        }

        static float CurrentChartBpm()
        {
            float spb = chart.SecondsPerBeat(Math.Max(0f, levelTimer));
            return spb > 0.05f ? Math.Clamp(60f / spb, 40f, 220f) : 100f;
        }

        static float ErrorWeightFor(Judgement j) => j switch
        {
            Judgement.Perfect => 0.0f,
            Judgement.Good    => 0.10f,
            Judgement.Okay    => 0.35f,
            _                 => 1.0f
        };

        static void RecordStorySymbolOutcome(MusicSymbol s, Judgement j)
        {
            if (isPracticeRun || autoplay || editor.IsOpen || !s.IsPlayable) return;

            float err = ErrorWeightFor(j);
            RecordOverallAttempt(err);
            bool bassOn = BassClefOnAt(s.TimeSeconds);

            // 1. Register / Clef / Ledger Lines
            if (s.OnBassStaff && bassOn)
            {
                RecordSkillAttempt("bass_basics", err);
            }
            else
            {
                if (s.TrebleStep < 0 || s.TrebleStep > 8)
                    RecordSkillAttempt("treble_ledger", err);
                else
                    RecordSkillAttempt("treble_full", err);
            }

            // 2. Accidentals / Key Signatures
            var (_, absAcc) = StaffMath.Spell(s.MidiPitch, chart.KeySignature);
            if (s.AccidentalToDraw != 0 || absAcc != 0)
                RecordSkillAttempt("accidentals", err);

            // 3. Harmonic Intervals (simultaneous note stacks)
            int stackCount = chart.Symbols.Count(n => n.IsPlayable && n.ChordID == s.ChordID);
            if (stackCount >= 2)
                RecordSkillAttempt("harmonic_intervals", err);

            // 4. Melodic Leaps (distance from previous note on same stave)
            ref int? prevPitch = ref (s.OnBassStaff ? ref lastStoryBassPitch : ref lastStoryTreblePitch);
            if (prevPitch.HasValue)
            {
                int semi = Math.Abs(s.MidiPitch - prevPitch.Value);
                if (semi >= 8) RecordSkillAttempt("wide_leaps", err);
                else if (semi >= 5) RecordSkillAttempt("medium_leaps", err);
                else if (semi >= 1 && semi <= 4) RecordSkillAttempt("steps_skips", err);
            }
            prevPitch = s.MidiPitch;

            // 5. Rhythms
            if (s.IsDotted || s.IsTriplet || s.HasTie)
                RecordSkillAttempt("dotted_syncopated", err);
            else if (s.Type is SymbolType.Eighth or SymbolType.Sixteenth)
                RecordSkillAttempt("eighth_rhythm", err);

            // 6. Two-Hand Coordination
            if (twoHandedNow || (bassOn && chart.Zones.Any(z => z.IsBass != s.OnBassStaff && s.TimeSeconds >= z.StartTime - 0.1f && s.TimeSeconds <= z.EndTime + 0.1f)))
                RecordSkillAttempt("two_hand_split", err);
        }

        static void RecordStoryZoneOutcome(CompingZone z, Judgement j)
        {
            if (isPracticeRun || autoplay || editor.IsOpen) return;
            float err = ErrorWeightFor(j);
            RecordOverallAttempt(err);

            if (z.PitchClasses.Count >= 4) RecordSkillAttempt("seventh_chords", err);
            else RecordSkillAttempt("major_minor_triads", err);

            if (twoHandedNow || z.IsBass) RecordSkillAttempt("two_hand_split", err);
        }

        static void RecordStoryWrongKey(int pitch)
        {
            if (isPracticeRun || autoplay || editor.IsOpen) return;
            var target = ClosestNote(_ => true);
            if (target == null) return;

            int diff = Math.Abs(pitch - target.MidiPitch);
            if (diff == 1) RecordSkillAttempt("accidentals", 0.85f);
            else if (diff == 12) RecordSkillAttempt("wide_leaps", 0.85f);
        }

        static void CompleteStoryRun(bool failed)
        {
            if (autoplay || editor.IsOpen) return;
            SaveSkillStats();

            // Pick the strongest struggle from this specific run (needs at least 3 encounters and >= 25% avg error)
            lastRunRecommendedSkill = null;
            float bestRate = 0.25f;
            foreach (var (skillId, data) in storyRunSkills)
            {
                if (data.attempts < 3) continue;
                float rate = data.errorSum / data.attempts;
                if (rate > bestRate)
                {
                    bestRate = rate;
                    var skill = FindPracticeSkill(skillId);
                    lastRunRecommendedSkill = skill;
                    int avgBpm = (int)MathF.Round((data.bpmSum / data.attempts) / 5f) * 5;
                    lastRunSuggestedBpm = Math.Clamp(avgBpm, skill.MinBpm, skill.MaxBpm);
                }
            }

            // Fallback to overall top recommended skill if they failed or scored under 90%
            if (lastRunRecommendedSkill == null && (failed || Accuracy < 90f))
            {
                var top = GetRecommendedSkills().FirstOrDefault();
                if (!string.IsNullOrEmpty(top.Id))
                {
                    lastRunRecommendedSkill = top;
                    lastRunSuggestedBpm = SuggestedBpmFor(top);
                }
            }
        }

        // =====================================================================
        //  Procedural Woodblock Metronome Audio
        // =====================================================================
        static Sound sfxMetronomeHigh, sfxMetronomeLow;
        static Sound guidedKeySound;
        static bool hasGuidedSound;
        static bool hasMetronomeAudio;
        static int lastMetronomeBeat = int.MinValue;

        static void InitPracticeAudio()
        {
            if (hasMetronomeAudio) return;
            try
            {
                sfxMetronomeHigh = CreateMetronomeSound(1180f, 0.032f, 0.65f);
                sfxMetronomeLow  = CreateMetronomeSound(820f,  0.028f, 0.45f);
                hasMetronomeAudio = true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[Practice] Metronome audio init failed: " + ex.Message);
            }
        }

        static void UnloadPracticeAudio()
        {
            if (hasGuidedSound)
            {
                Raylib.UnloadSound(guidedKeySound);
                hasGuidedSound = false;
            }
            if (!hasMetronomeAudio) return;
            Raylib.UnloadSound(sfxMetronomeHigh);
            Raylib.UnloadSound(sfxMetronomeLow);
            hasMetronomeAudio = false;
        }

        static Sound CreateMetronomeSound(float freqHz, float durationSec, float gain, bool pitched = false)
        {
            const int sampleRate = 44100;
            int samples = Math.Max(1, (int)(sampleRate * durationSec));
            int dataBytes = samples * 2; // 16-bit mono PCM
            byte[] wav = new byte[44 + dataBytes];

            using (var ms = new MemoryStream(wav))
            using (var bw = new BinaryWriter(ms, Encoding.ASCII))
            {
                bw.Write("RIFF".ToCharArray());
                bw.Write(36 + dataBytes);
                bw.Write("WAVE".ToCharArray());
                bw.Write("fmt ".ToCharArray());
                bw.Write(16);               // PCM chunk size
                bw.Write((short)1);         // PCM format
                bw.Write((short)1);         // Mono
                bw.Write(sampleRate);
                bw.Write(sampleRate * 2);   // Byte rate
                bw.Write((short)2);         // Block align
                bw.Write((short)16);        // Bits per sample
                bw.Write("data".ToCharArray());
                bw.Write(dataBytes);

                for (int i = 0; i < samples; i++)
                {
                    float t = i / (float)sampleRate;
                    float env = pitched ? Math.Min(1f, t / 0.004f) * MathF.Exp(-t * 14f) : MathF.Exp(-t * 110f);
                    float click = MathF.Sin(MathF.Tau * freqHz * t) * 0.75f
                                + MathF.Sin(MathF.Tau * freqHz * (pitched ? 2f : 2.4f) * t) * 0.25f;
                    short s = (short)Math.Clamp(click * env * gain * 32767f, -32767f, 32767f);
                    bw.Write(s);
                }
            }

            Wave wave = Raylib.LoadWaveFromMemory(".wav", wav);
            try { return Raylib.LoadSoundFromWave(wave); }
            finally { Raylib.UnloadWave(wave); }
        }

        static void UpdatePracticeMetronome()
        {
            if (!isPracticeRun || practiceBackingMode != PracticeBackingMode.Click || !hasMetronomeAudio) return;
            // Triggered AvLatency early so the tick is heard on the beat (the game clock runs on heard time)
            double beatPos = chart.BeatPosition(levelTimer + AvLatency);
            int curBeat = (int)Math.Floor(beatPos);
            if (curBeat == lastMetronomeBeat) return;

            // Tick during the final 1-bar countdown (4-3-2-1) and through the last bar of music
            if (curBeat >= -chart.TimeSigNum && levelTimer <= chart.LastMusicTime + 0.05f)
            {
                lastMetronomeBeat = curBeat;
                int beatInBar = ((curBeat % chart.TimeSigNum) + chart.TimeSigNum) % chart.TimeSigNum;
                Sound tick = beatInBar == 0 ? sfxMetronomeHigh : sfxMetronomeLow;
                Raylib.SetSoundVolume(tick, masterVolume);
                Raylib.PlaySound(tick);
            }
        }

        // =====================================================================
        //  Procedural Drill Generator (DryWetMidi -> LevelLoader.LoadChart)
        // =====================================================================
        static void StartPracticeDrill(PracticeSkill skill, int bpm, int bars, bool randomKey)
        {
#if DEV_TOOLS
            // The audition loop streams its own WAV; stop it so it doesn't keep playing over the drill
            showAuditionPanel = false;
            StopAuditionLoop();
#endif
            activePracticeSkill = skill;
            activePracticeBpm = Math.Clamp(bpm, skill.MinBpm, skill.MaxBpm);
            activePracticeBars = bars;
            practiceRatingThisRun = 0;

            int keySig = PickDrillKeySignature(skill, randomKey);
            activeArrangement = CreateDrillArrangement(skill, activePracticeBpm, keySig, activePracticeBars);

            var midi = GeneratePracticeMidi(skill, activePracticeBpm, activePracticeBars, keySig, activeArrangement);
            var warnings = new List<string>();
            var practiceChart = LevelLoader.LoadChart(midi, warnings, detectTriplets: false);

            var practiceLevel = new LevelData
            {
                Config = new LevelConfig
                {
                    SongName = $"{skill.Name}  ({activePracticeBpm} BPM)",
                    Author = practiceBackingMode == PracticeBackingMode.Groove
                        ? $"{activeArrangement.Groove.Name} / {activeArrangement.Progression.Name}"
                        : "Practice Mode",
                    Genre = CategoryDisplayName(skill.Category),
                    InitialBassClef = skill.HandMode != PracticeHandMode.TrebleOnly,
                    InitialLowNoteGuide = skill.ShowLowNoteGuide,
                    InitialBackground = "bg_default",
                    InitialBackgroundColorHex = "#242D47",
                    InitialStaveColorHex = "#FFFFFF",
                    InitialNoteColorHex = "#FFFFFF",
                    InitialFloor = "floor_default",
                    InitialFloorColorHex = "#7A88B4"
                }
            };
            practiceLevel.Warnings.AddRange(warnings);

            // Release any prior music stream before overwriting practice_backing.wav
            UnloadLevelMusic();
            string? bakedWav = practiceBackingMode == PracticeBackingMode.Groove
                ? BakeBackingWithProgress(activeArrangement, activePracticeBars, practiceChart.LeadIn)
                : null;

            StartPracticeLevel(practiceChart, practiceLevel, bakedWav);
        }

        /// <summary>
        /// Short drills bake in a second or two, so they run inline as before. Long drills (24/48 bars, which can
        /// be several minutes of audio at slow tempos) bake on a worker thread while this keeps drawing a small
        /// "building" screen, so the window never freezes or shows the macOS spinner.
        /// </summary>
        static string? BakeBackingWithProgress(DrillArrangement arr, int bars, float leadIn)
        {
            double seconds = bars * 4 * 60.0 / Math.Max(30, arr.Bpm);
            if (seconds < 50) return BakePracticeBackingTrack(arr, bars, leadIn);

            var task = System.Threading.Tasks.Task.Run(() => BakePracticeBackingTrack(arr, bars, leadIn));
            Raylib.EndDrawing();                               // close the frame the caller opened
            float t = 0f;
            while (!task.IsCompleted && !Raylib.WindowShouldClose())
            {
                t += Raylib.GetFrameTime();
                Raylib.BeginDrawing();
                Raylib.ClearBackground(Theme.Background);
                float cx = Raylib.GetScreenWidth() * 0.5f, cy = Raylib.GetScreenHeight() * 0.5f;
                Ui.TextCentered("Building backing track", cx, cy - 40, 44, Theme.Text, Ui.Display);
                Ui.TextCentered($"{bars} bars", cx, cy + 14, 24, Theme.TextDim, Ui.Body);
                for (int i = 0; i < 3; i++)
                {
                    float a = 0.35f + 0.65f * MathF.Max(0f, MathF.Sin(t * 5f - i * 0.9f));
                    Raylib.DrawCircle((int)(cx - 24 + i * 24), (int)(cy + 70), 7, Theme.WithAlpha(Theme.Accent, a));
                }
                Raylib.EndDrawing();
            }
            Raylib.BeginDrawing();                             // reopen so the caller's EndDrawing still pairs up
            Raylib.ClearBackground(Theme.Background);
            try { return task.Result; }
            catch (AggregateException ex)
            {
                Console.WriteLine("[Practice] Backing bake failed: " + ex.InnerException?.Message);
                return null;
            }
        }

        static int PickDrillKeySignature(PracticeSkill skill, bool randomKey)
        {
            if (randomKey)
            {
                int[] pool = { -3, -2, -1, 0, 1, 2, 3 };
                return pool[practiceRng.Next(pool.Length)];
            }
            if (skill.AllowedKeySigs is { Length: > 0 })
                return skill.AllowedKeySigs[practiceRng.Next(skill.AllowedKeySigs.Length)];
            return 0;
        }

        static List<int> BuildDiatonicScale(int keySig, int minPitch, int maxPitch)
        {
            int tonic = ((keySig * 7) % 12 + 12) % 12;
            int[] major = { 0, 2, 4, 5, 7, 9, 11 };
            var scale = new List<int>();
            for (int p = minPitch; p <= maxPitch; p++)
            {
                int pc = ((p - tonic) % 12 + 12) % 12;
                if (Array.IndexOf(major, pc) >= 0) scale.Add(p);
            }
            if (scale.Count == 0) scale.Add(Math.Clamp(minPitch, 21, 108));
            return scale;
        }

        static int PitchClassOf(int midi) => ((midi % 12) + 12) % 12;
        static MidiFile GeneratePracticeMidi(PracticeSkill skill, int bpm, int bars, int keySig, DrillArrangement arr)
        {
            const int Tpq = 480;
            const int BarTicks = Tpq * 4;
            long totalTicks = (long)bars * BarTicks;
            var rng = practiceRng;
            int tonicPc = ((keySig * 7) % 12 + 12) % 12;

            var notes = new List<Note>();
            void AddNote(int pitch, long start, long len, int channel)
            {
                int clamped = Math.Clamp(pitch, 21, 108);
                notes.Add(new Note((SevenBitNumber)clamped, Math.Max(60, len), Math.Max(0, start))
                {
                    Channel = (FourBitNumber)channel,
                    Velocity = (SevenBitNumber)100
                });
            }

            var scale = BuildDiatonicScale(keySig, skill.MinPitch, skill.MaxPitch);
            var scalePcs = new HashSet<int>(scale.Select(PitchClassOf));

            // ---------------- Harmony helpers ----------------
            HashSet<int> ChordAt(long tick)
            {
                tick = Math.Clamp(tick, 0, Math.Max(0, totalTicks - 1));
                return arr.ChordPitchClassesAt((int)(tick / BarTicks), (tick % BarTicks) / (double)Tpq);
            }

            bool IsChordTone(int p, long tick) => ChordAt(tick).Contains(PitchClassOf(p));

            // A non-chord tone a semitone away from a sounding chord tone rubs audibly against the backing.
            bool Clashes(int p, HashSet<int> pcs)
            {
                int pc = PitchClassOf(p);
                if (pcs.Contains(pc)) return false;
                foreach (int c in pcs)
                {
                    int d = (pc - c + 12) % 12;
                    if (d == 1 || d == 11) return true;
                }
                return false;
            }

            bool ClashesOver(int p, long tick, long dur) =>
                Clashes(p, ChordAt(tick)) || Clashes(p, ChordAt(tick + Math.Max(1, dur) - 1));

            // 2 = strong (beats 1 and 3, or a chord change), 1 = other beats, 0 = off-beat subdivisions
            int Strength(long tick)
            {
                if (tick % (Tpq * 2) == 0) return 2;
                if (tick > 0 && !ChordAt(tick).SetEquals(ChordAt(tick - 1))) return 2;
                return tick % Tpq == 0 ? 1 : 0;
            }

            // Tonic-based five-finger position, kept close to the drill's written range
            List<int> FiveFingerPosition()
            {
                int lo = skill.MinPitch + ((tonicPc - PitchClassOf(skill.MinPitch)) + 12) % 12;
                if (lo > skill.MinPitch + 7) lo -= 12;
                var pos = BuildDiatonicScale(keySig, lo, lo + 9).Take(5).ToList();
                return pos.Count >= 3 ? pos : scale.Take(Math.Min(5, scale.Count)).ToList();
            }

            switch (skill.Pattern)
            {
                case PracticePattern.Landmarks:
                    {
                        // Middle C, treble G and high C are the "landmarks": they land on the strong beats and the
                        // line moves to them by gentle steps/skips, so the eye learns to find them instantly.
                        var landmarks = scale.Where(p => p is 60 or 67 or 72).ToList();
                        if (landmarks.Count < 2)
                            landmarks = scale.Where(p => PitchClassOf(p) == tonicPc || PitchClassOf(p) == (tonicPc + 7) % 12).ToList();
                        var anchors = new HashSet<int>(landmarks.Count > 0 ? landmarks : scale);

                        var melody = ComposeCoherentMelody(arr, bars, keySig,
                            new MelodyConfig(_ => scale, RhythmTier: 0, AllowedSteps: new[] { 1, 2 },
                                AnchorPitches: anchors, AnchorWeight: 4.0, CoverageWeight: 0.6, Density: 0.45), rng);
                        foreach (var ev in melody) AddNote(ev.Midi, ev.StartTick, ev.DurTicks, 0);
                        break;
                    }

                case PracticePattern.StepwiseAndSkips:
                case PracticePattern.BassClefBasics:
                    {
                        bool bass = skill.Pattern == PracticePattern.BassClefBasics;
                        int ch = skill.HandMode == PracticeHandMode.BassOnly ? 3 : 0;
                        int[] steps = skill.AllowedSteps is { Length: > 0 } ? skill.AllowedSteps : new[] { 1, 2 };

                        // Full-stave drills tour every line and space; bass basics also leans on C3 and F3
                        HashSet<int>? bassAnchors = bass ? new HashSet<int>(scale.Where(p => p is 48 or 53)) : null;
                        var melody = ComposeCoherentMelody(arr, bars, keySig,
                            new MelodyConfig(_ => scale, RhythmTier: 0, AllowedSteps: steps,
                                AnchorPitches: bassAnchors is { Count: > 0 } ? bassAnchors : null, AnchorWeight: 1.4,
                                CoverageWeight: 2.0, Density: 0.6), rng);
                        foreach (var ev in melody) AddNote(ev.Midi, ev.StartTick, ev.DurTicks, ch);
                        break;
                    }

                case PracticePattern.LedgerLines:
                    {
                        // Each 2-bar phrase lives below or above the stave. The zone includes a couple of stave
                        // notes so the line can walk out onto the ledger lines, but the ledger notes get the beats.
                        var lowZone = scale.Where(p => p <= 65).ToList();
                        var highZone = scale.Where(p => p >= 76).ToList();
                        var ledgerNotes = new HashSet<int>(scale.Where(p => p <= 60 || p >= 79));
                        bool startLow = rng.Next(2) == 0;

                        List<int> PoolForLedgerBar(int barIdx)
                        {
                            bool useLow = ((barIdx / 2) % 2 == 0) ? startLow : !startLow;
                            return (useLow && lowZone.Count >= 3) ? lowZone
                                 : (highZone.Count >= 3 ? highZone : scale);
                        }

                        var melody = ComposeCoherentMelody(arr, bars, keySig,
                            new MelodyConfig(PoolForLedgerBar, RhythmTier: 0, AllowedSteps: new[] { 1, 2, 3 },
                                AnchorPitches: ledgerNotes, AnchorWeight: 2.6, CoverageWeight: 1.6, Density: 0.5), rng);
                        foreach (var ev in melody) AddNote(ev.Midi, ev.StartTick, ev.DurTicks, 0);
                        break;
                    }

                case PracticePattern.Accidentals:
                    {
                        // 1. A real diatonic tune in the drill's key signature
                        var line = ComposeCoherentMelody(arr, bars, keySig,
                            new MelodyConfig(_ => scale, RhythmTier: 0, AllowedSteps: new[] { 1, 2 },
                                CoverageWeight: 1.2, Density: 0.6), rng);

                        // 2. Chromatic colour: approach notes a half step from the next chord tone, and chromatic
                        //    passing notes between whole steps. Two passes so every bar gets something to read.
                        int target = Math.Max(4, bars);
                        int made = 0;
                        for (int pass = 0; pass < 2 && made < target; pass++)
                        {
                            double chance = pass == 0 ? 0.55 : 0.85;
                            var barsWith = new HashSet<int>();
                            for (int k = 0; k < line.Count; k++)
                                if (!scalePcs.Contains(PitchClassOf(line[k].Midi))) barsWith.Add((int)(line[k].StartTick / BarTicks));

                            for (int k = 1; k < line.Count; k++)
                            {
                                var prev = line[k - 1];
                                var next = line[k];
                                int bar = (int)(prev.StartTick / BarTicks);
                                if (pass == 1 && barsWith.Contains(bar)) continue;
                                if (!scalePcs.Contains(PitchClassOf(prev.Midi))) continue;
                                if (k >= 2 && !scalePcs.Contains(PitchClassOf(line[k - 2].Midi))) continue;
                                if (Strength(prev.StartTick) == 2 || prev.DurTicks > Tpq || !IsChordTone(next.Midi, next.StartTick)) continue;
                                if (prev.StartTick + prev.DurTicks != next.StartTick || rng.NextDouble() > chance) continue;

                                int below = next.Midi - 1, above = next.Midi + 1;
                                int before = k >= 2 ? line[k - 2].Midi : prev.Midi;
                                bool Ok(int c) => !scalePcs.Contains(PitchClassOf(c)) && c >= skill.MinPitch && c <= skill.MaxPitch
                                                  && Math.Abs(c - before) <= 5;
                                bool belowOk = Ok(below), aboveOk = Ok(above);
                                if (!belowOk && !aboveOk) continue;

                                // Prefer the side the line is already coming from, so it reads as a passing note
                                bool fromBelow = before < next.Midi;
                                int approach = belowOk && aboveOk ? (fromBelow ? below : above) : belowOk ? below : above;
                                line[k - 1] = prev with { Midi = approach };
                                barsWith.Add(bar);
                                made++;
                                k++; // Never chain two consecutive chromatic notes
                            }
                        }

                        foreach (var ev in line) AddNote(ev.Midi, ev.StartTick, ev.DurTicks, 0);
                        break;
                    }

                case PracticePattern.MelodicIntervals:
                    {
                        int[] steps = skill.AllowedSteps is { Length: > 0 } ? skill.AllowedSteps : new[] { 1, 2 };
                        List<MelodyNoteEvent> melody;
                        if (steps.Max() <= 2)
                        {
                            // Steps & skips: a flowing tune in which every move is a step or a skip (no repeats)
                            melody = ComposeCoherentMelody(arr, bars, keySig,
                                new MelodyConfig(_ => scale, RhythmTier: 0, AllowedSteps: steps, StrictSteps: true,
                                    CoverageWeight: 1.6, Density: 0.65), rng);
                        }
                        else
                        {
                            // Leaps: notes come in pairs, the second leaps by the drilled interval and the next
                            // pair reconnects by step, so it still sings like a melody (think "Somewhere over the rainbow")
                            melody = ComposeCoherentMelody(arr, bars, keySig,
                                new MelodyConfig(_ => scale, RhythmTier: 0, AllowedSteps: steps, PairedLeaps: steps,
                                    CoverageWeight: 1.4, Density: 0.5), rng);
                        }
                        foreach (var ev in melody) AddNote(ev.Midi, ev.StartTick, ev.DurTicks, 0);
                        break;
                    }

                case PracticePattern.HarmonicIntervals:
                    {
                        // Top voice is a proper melody; the lower note sits a drilled interval below it
                        int[] steps = skill.AllowedSteps is { Length: > 0 } ? skill.AllowedSteps : new[] { 2, 4, 5, 7 };
                        int minGap = steps.Min();
                        var topScale = scale.Where(p => scale.IndexOf(p) >= minGap).ToList();
                        if (topScale.Count < 4) topScale = scale;

                        // Two notes at once takes reading time, so dyads are long: mostly semibreves, sometimes a
                        // pair of minims (always when the chord changes mid-bar), with a breath at some phrase ends.
                        // The top voice moves by step or skip and leans on chord tones.
                        var top = new List<(int Midi, long StartTick, long DurTicks)>();
                        int topIdx = topScale.Count / 2;
                        int TopPitchFor(long tick, bool first)
                        {
                            int bestI = topIdx;
                            double best = double.MinValue;
                            for (int i = 0; i < topScale.Count; i++)
                            {
                                int d = Math.Abs(i - topIdx);
                                if (!first && (d == 0 || d > 2)) continue;   // step or skip, no repeats
                                double sc = rng.NextDouble() * 1.4;
                                if (IsChordTone(topScale[i], tick)) sc += 2.0;
                                sc -= Math.Abs(i - topScale.Count / 2.0) * 0.12;  // drift back towards the middle
                                if (sc > best) { best = sc; bestI = i; }
                            }
                            topIdx = bestI;
                            return topScale[bestI];
                        }
                        for (int b = 0; b < bars; b++)
                        {
                            long bs = (long)b * BarTicks, half = BarTicks / 2;
                            bool last = b == bars - 1;
                            bool midChange = !ChordAt(bs).SetEquals(ChordAt(bs + half));
                            bool breath = !last && b % 4 == 3 && rng.NextDouble() < 0.45;
                            bool minims = !last && (midChange || breath || rng.NextDouble() < 0.30);
                            if (!minims) top.Add((TopPitchFor(bs, b == 0), bs, BarTicks));
                            else
                            {
                                top.Add((TopPitchFor(bs, b == 0), bs, half));
                                if (!breath) top.Add((TopPitchFor(bs + half, false), bs + half, half));
                            }
                        }

                        int lastStep = -1, sameRun = 0, lastLow = -1;
                        foreach (var ev in top)
                        {
                            int ti = scale.IndexOf(ev.Midi);
                            int bestLow = -1, bestStep = -1;
                            double bestScore = double.MinValue;
                            foreach (int st in steps)
                            {
                                int li = ti - st;
                                if (ti < 0 || li < 0) continue;
                                int lo = scale[li];
                                double sc = rng.NextDouble() * 1.5;
                                sc += IsChordTone(lo, ev.StartTick) ? 3.0 : -1.0;
                                if (ClashesOver(lo, ev.StartTick, ev.DurTicks)) sc -= 20.0;
                                if (ev.Midi - lo == 6) sc -= 4.0;                       // no tritone dyads
                                if (st == lastStep) sc -= sameRun >= 1 ? 2.5 : 0.8;   // vary the interval
                                if (lastLow >= 0) sc -= Math.Abs(lo - lastLow) * 0.15;
                                if (sc > bestScore) { bestScore = sc; bestLow = lo; bestStep = st; }
                            }
                            AddNote(ev.Midi, ev.StartTick, ev.DurTicks, 0);
                            if (bestLow >= 0)
                            {
                                AddNote(bestLow, ev.StartTick, ev.DurTicks, 0);
                                sameRun = bestStep == lastStep ? sameRun + 1 : 0;
                                lastStep = bestStep;
                                lastLow = bestLow;
                            }
                        }
                        break;
                    }

                case PracticePattern.TriadZones:
                case PracticePattern.TriadInversions:
                case PracticePattern.SeventhChordZones:
                    {
                        bool sevenths = skill.Pattern == PracticePattern.SeventhChordZones;
                        List<int>? prevVoicing = null;

                        // How far a voicing sits outside the drill's range (0 = fits)
                        int Overshoot(List<int> v) =>
                            Math.Max(0, skill.MinPitch - v.Min()) + Math.Max(0, v.Max() - skill.MaxPitch);

                        for (long barStart = 0; barStart < totalTicks; barStart += BarTicks)
                        {
                            int barNum = (int)(barStart / BarTicks);
                            var ch = arr.ChordAtBar(barNum);
                            int rootPc = (tonicPc + ch.SemitoneOffset) % 12;

                            // Core chord shape: root, 3rd/sus, 5th (+7th). Extensions like add9 are dropped.
                            var shape = ch.Intervals.Where(iv => iv < 12).Distinct().OrderBy(iv => iv).Take(sevenths ? 4 : 3).ToList();
                            if (sevenths && shape.Count < 4)
                            {
                                // Diatonic 7th above the root (so V gets a dominant 7th, I and IV a major 7th)
                                int sev = scalePcs.Contains((rootPc + 11) % 12) ? 11 : 10;
                                shape.Add(sev);
                            }

                            var options = new List<List<int>>();
                            for (int oct = 3; oct <= 6; oct++)
                            {
                                int root = oct * 12 + rootPc;
                                var rootPos = shape.Select(iv => root + iv).ToList();
                                if (skill.Pattern == PracticePattern.TriadInversions)
                                {
                                    for (int inv = 1; inv <= 2; inv++)
                                    {
                                        var v = rootPos.ToList();
                                        for (int k = 0; k < inv; k++) v[k] += 12;
                                        v.Sort();
                                        options.Add(v);
                                    }
                                }
                                else options.Add(rootPos);
                            }

                            // Fit the range first, then voice-lead smoothly from the previous chord
                            List<int> chosen = options[0];
                            double bestCost = double.MaxValue;
                            foreach (var v in options)
                            {
                                double cost = Overshoot(v) * 10.0 + rng.NextDouble() * 1.5;
                                if (prevVoicing != null)
                                    cost += v.Sum(p => prevVoicing.Min(q => Math.Abs(p - q))) * 0.35;
                                else
                                    cost += Math.Abs(v.Average() - (skill.MinPitch + skill.MaxPitch) / 2.0) * 0.2;
                                if (cost < bestCost) { bestCost = cost; chosen = v; }
                            }
                            prevVoicing = chosen;

                            // 3 beats hold + 1 beat rest so each chord zone reads cleanly on the stave
                            foreach (int p in chosen)
                                AddNote(p, barStart, Tpq * 3, 1); // Channel 1 = TrebleZoneChannel
                        }
                        break;
                    }

                case PracticePattern.EighthNoteRhythm:
                case PracticePattern.DottedSyncopated:
                    {
                        var hand = FiveFingerPosition();
                        bool dotted = skill.Pattern == PracticePattern.DottedSyncopated;

                        var melody = ComposeCoherentMelody(arr, bars, keySig,
                            new MelodyConfig(
                                _ => hand,
                                RhythmTier: dotted ? 2 : 1,
                                AllowedSteps: new[] { 1, 2 },
                                AllowRepeats: true,
                                AllowBarlineTies: dotted,
                                CoverageWeight: 1.0,
                                Density: 0.6), rng);
                        foreach (var ev in melody) AddNote(ev.Midi, ev.StartTick, ev.DurTicks, 0);
                        break;
                    }

                case PracticePattern.TwoHandSplit:
                    {
                        var trebleScale = BuildDiatonicScale(keySig, 60, 72);
                        List<int>? prevLh = null;

                        // Left hand: smooth voice-led bass chord zones (Channel 2)
                        for (int b = 0; b < bars; b++)
                        {
                            long barStart = (long)b * BarTicks;
                            var ch = arr.ChordAtBar(b);
                            int rootPc = (tonicPc + ch.SemitoneOffset) % 12;
                            var triad = ch.Intervals.Where(iv => iv < 12).Distinct().OrderBy(iv => iv).Take(3).ToList();

                            List<int> lh = new();
                            double bestCost = double.MaxValue;
                            for (int inv = 0; inv < 3; inv++)
                            {
                                foreach (int rootMidi in new[] { 36 + rootPc, 48 + rootPc })
                                {
                                    var v = triad.Select(iv => rootMidi + iv).ToList();
                                    for (int k = 0; k < inv; k++) v[k] += 12;
                                    double cost = Math.Max(0, 45 - v.Min()) * 4 + Math.Max(0, v.Max() - 59) * 4 + inv * 0.8;
                                    if (prevLh != null) cost += v.Sum(p => prevLh.Min(q => Math.Abs(p - q))) * 0.25;
                                    if (cost < bestCost) { bestCost = cost; lh = v; }
                                }
                            }
                            prevLh = lh;
                            foreach (int p in lh) AddNote(p, barStart, Tpq * 3, 2);
                        }

                        // Right hand: coherent A - A' - B - A'' treble melody (Channel 0)
                        var rhMelody = ComposeCoherentMelody(arr, bars, keySig,
                            new MelodyConfig(_ => trebleScale, RhythmTier: 0, AllowedSteps: new[] { 1, 2, 3 },
                                CoverageWeight: 1.2, Density: 0.5), rng);
                        foreach (var ev in rhMelody) AddNote(ev.Midi, ev.StartTick, ev.DurTicks, 0);
                        break;
                    }
            }

            // The backing track's subtle lead line reads the player's part so it can answer it instead of clashing
            arr.PlayerNotes = notes.Select(n => (n.Time / (double)Tpq, n.Length / (double)Tpq, (int)n.NoteNumber, (int)n.Channel)).ToArray();

            var track = new TrackChunk(
                new SetTempoEvent(60_000_000L / Math.Max(20, bpm)),
                new TimeSignatureEvent(4, 4),
                new KeySignatureEvent((sbyte)Math.Clamp(keySig, -7, 7), 0)
            );

            using (var mgr = track.ManageNotes())
                mgr.Objects.Add(notes);

            return new MidiFile(track) { TimeDivision = new TicksPerQuarterNoteTimeDivision(Tpq) };
        }

        // =====================================================================
        //  Practice Room Screen (UI)
        // =====================================================================
        static bool PracticeOverlayOpen =>
#if DEV_TOOLS
            showAuditionPanel;
#else
            false;
#endif

        static string CategoryDisplayName(PracticeCategory c) => c switch
        {
            PracticeCategory.Notes     => "NOTES",
            PracticeCategory.Intervals => "INTERVALS",
            PracticeCategory.Chords    => "CHORDS",
            PracticeCategory.Rhythm    => "RHYTHM",
            PracticeCategory.TwoHand   => "TWO-HAND",
            _ => "DRILL"
        };

        static string HandModeDisplayName(PracticeHandMode h) => h switch
        {
            PracticeHandMode.TrebleOnly => "Treble",
            PracticeHandMode.BassOnly   => "Bass Clef",
            PracticeHandMode.GrandStaff => "Grand Staff",
            _ => "Treble"
        };

        static string PitchLabel(int midi)
        {
            string[] names = { "C", "C#", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B" };
            return names[((midi % 12) + 12) % 12] + (midi / 12 - 1);
        }

        static List<PracticeSkill> FilteredPracticeSkills() =>
            practiceCategoryIndex == 0
                ? MenuSkills.ToList()
                : MenuSkills.Where(s => (int)s.Category == practiceCategoryIndex - 1).ToList();

        static void SelectPracticeSkill(PracticeSkill skill, bool snapBpm = true)
        {
            practiceSelectedId = skill.Id;
            if (snapBpm) practiceSelectedBpm = SuggestedBpmFor(skill);
            practiceSelectedBars = skill.DefaultBars;
        }

        static void JumpToPracticeSkill(PracticeSkill skill, int? overrideBpm = null)
        {
            practiceCategoryIndex = 0; // Show All so the row is guaranteed visible
            practiceSelectedId = skill.Id;
            practiceSelectedBpm = overrideBpm.HasValue
                ? Math.Clamp(overrideBpm.Value, skill.MinBpm, skill.MaxBpm)
                : SuggestedBpmFor(skill);
            practiceSelectedBars = skill.DefaultBars;

            var all = FilteredPracticeSkills();
            int idx = all.FindIndex(s => s.Id == skill.Id);
            if (idx >= 0) ScrollPracticeRowIntoView(idx, all.Count);
        }

        static void ScrollPracticeRowIntoView(int rowIndex, int totalRows)
        {
            const float rowH = 82f, gap = 10f;
            float listH = Math.Max(1f, screenHeight - 454f);
            float contentH = totalRows * (rowH + gap) - gap;
            float maxScroll = Math.Max(0f, contentH - listH + 8f);
            float rowTop = rowIndex * (rowH + gap);
            practiceScrollTarget = Math.Clamp(rowTop - listH * 0.35f, 0f, maxScroll);
        }

        static void DrawPracticeRoom(float dt)
        {
            DrawMenuBackdrop(dt, "bg_default");
            DrawScreenTitle("PRACTICE MODE", "Scrolling drills and guided note reading");
            LoadGuidedBestsOnce();

            #if DEV_TOOLS
            bool dismissedAudition = showAuditionPanel && BackPressed();
            if (dismissedAudition)
            {
                showAuditionPanel = false;
                StopAuditionLoop();
            }
            #else
            const bool dismissedAudition = false;
            #endif
            var prevBlock = Ui.MouseBlocked;
            if (PracticeOverlayOpen) Ui.MouseBlocked = _ => true;

            if (Ui.Button(new Rectangle(screenWidth - 220, 40, 180, 50), "Character Select", true, 24))
                BeginTransition(() => { stateBeforeRoster = currentState; SetState(GameState.CharacterSelect); });

            var recommended = GetRecommendedSkills();
            var filtered = FilteredPracticeSkills();
            var selected = FindPracticeSkill(practiceSelectedId);
            if (!filtered.Any(s => s.Id == selected.Id) && filtered.Count > 0)
            {
                selected = filtered[0];
                SelectPracticeSkill(selected);
            }

            // Layout metrics
            int leftX = 60;
            int leftW = (int)(screenWidth * 0.56f) - 70;
            int rightX = leftX + leftW + 30;
            int rightW = screenWidth - rightX - 60;
            int topY = 176;
            int bottomMargin = 130;

            // =================================================================
            //  1. TOP RECOMMENDED TAB (autoscrolls to recommended drill on click)
            // =================================================================
            var recTab = new Rectangle(leftX, topY, leftW, 56);
            bool hasRec = recommended.Count > 0;
            bool recHover = !PracticeOverlayOpen && hasRec && Raylib.CheckCollisionPointRec(Raylib.GetMousePosition(), recTab);
            var previewRec = hasRec ? recommended[practiceRecCycleIndex % recommended.Count] : default;

            Color recBg = !hasRec ? new Color(22, 24, 38, 190)
                        : recHover ? Theme.WithAlpha(Theme.Gold, 0.28f)
                        : Theme.WithAlpha(Theme.Gold, 0.14f);
            Color recBorder = !hasRec ? Theme.WithAlpha(Theme.TextFaint, 0.3f)
                            : recHover ? Color.White : Theme.Gold;

            Raylib.DrawRectangleRounded(recTab, 0.25f, 10, recBg);
            Raylib.DrawRectangleRoundedLinesEx(recTab, 0.25f, 10, hasRec ? 2.5f : 1.5f, recBorder);

            if (hasRec)
            {
                string badgeText = $"RECOMMENDED ({recommended.Count})";
                var bm = Ui.Measure(badgeText, 22, Ui.Body);
                var pill = new Rectangle(recTab.X + 14, recTab.Y + 12, bm.X + 24, 32);
                Raylib.DrawRectangleRounded(pill, 0.5f, 8, Theme.Gold);
                Ui.TextCentered(badgeText, pill.X + pill.Width / 2f, pill.Y + 5, 22, Theme.Background, Ui.Body);

                string recTitle = Ui.Fit(previewRec.Name, recTab.Width - pill.Width - 190, 26, Ui.Body);
                Ui.Text(recTitle, pill.X + pill.Width + 16, recTab.Y + 15, 26, Theme.Text, Ui.Body);
                Ui.TextRight("Jump to drill >", recTab.X + recTab.Width - 18, recTab.Y + 17, 22, Theme.Gold, Ui.Body);

                if (recHover && Raylib.IsMouseButtonPressed(MouseButton.Left))
                {
                    Raylib.PlaySound(sfxButtonRegular);
                    var target = recommended[practiceRecCycleIndex % recommended.Count];
                    practiceRecCycleIndex = (practiceRecCycleIndex + 1) % recommended.Count;
                    JumpToPracticeSkill(target);
                    filtered = FilteredPracticeSkills();
                    selected = target;
                }
            }
            else
            {
                Ui.Text("RECOMMENDED   /   Play Story Mode to unlock tailored drill suggestions",
                    recTab.X + 20, recTab.Y + 16, 22, Theme.TextDim, Ui.Body);
            }

            // =================================================================
            //  2. CATEGORY FILTER TABS
            // =================================================================
            float catY = topY + 68;
            float catGap = 8f;
            float catW = (leftW - catGap * (PracticeCategoryLabels.Length - 1)) / PracticeCategoryLabels.Length;
            for (int i = 0; i < PracticeCategoryLabels.Length; i++)
            {
                var r = new Rectangle(leftX + i * (catW + catGap), catY, catW, 44);
                bool active = practiceCategoryIndex == i;
                bool hover = !PracticeOverlayOpen && Raylib.CheckCollisionPointRec(Raylib.GetMousePosition(), r);
                Color fill = active ? Theme.Accent : hover ? Theme.WithAlpha(Theme.Accent, 0.25f) : new Color(24, 26, 42, 220);
                Color border = active ? Theme.Accent : hover ? Theme.Accent : Theme.WithAlpha(Theme.TextFaint, 0.35f);

                Raylib.DrawRectangleRounded(r, 0.3f, 8, fill);
                Raylib.DrawRectangleRoundedLinesEx(r, 0.3f, 8, active ? 2.5f : 1.5f, border);
                float tabSize = Math.Min(22f, 22f * (r.Width - 8f) / Ui.Measure(PracticeCategoryLabels[i], 22f, Ui.Body).X);
                Ui.TextCentered(PracticeCategoryLabels[i], r.X + r.Width / 2f, r.Y + (44f - tabSize) / 2f, tabSize, active ? Color.White : Theme.TextDim, Ui.Body);

                if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left))
                {
                    Raylib.PlaySound(sfxButtonRegular);
                    practiceCategoryIndex = i;
                    practiceScrollY = practiceScrollTarget = 0f;
                    filtered = FilteredPracticeSkills();
                    if (filtered.Count > 0 && !filtered.Any(s => s.Id == practiceSelectedId))
                    {
                        selected = filtered[0];
                        SelectPracticeSkill(selected);
                    }
                    ScrollPracticeRowIntoView(filtered.FindIndex(s => s.Id == selected.Id), filtered.Count);
                    practiceScrollY = practiceScrollTarget;
                }
            }

            // =================================================================
            //  3. SCROLLABLE DRILL LIST
            // =================================================================
            var listPanel = new Rectangle(leftX, catY + 56, leftW, screenHeight - (catY + 56) - bottomMargin);
            Ui.Panel(listPanel, 0.05f, 3f);
            var listInner = Ui.Inset(listPanel, 12);

            const float rowH = 82f, rowGap = 10f;
            float contentH = filtered.Count * (rowH + rowGap) - rowGap;
            float maxScroll = Math.Max(0f, contentH - listInner.Height + 8f);

            // Keyboard & mouse wheel navigation
            int curIdx = filtered.FindIndex(s => s.Id == selected.Id);
            if (!PracticeOverlayOpen && Raylib.IsKeyPressed(KeyboardKey.Down) && curIdx < filtered.Count - 1)
            {
                selected = filtered[curIdx + 1];
                SelectPracticeSkill(selected);
                ScrollPracticeRowIntoView(curIdx + 1, filtered.Count);
            }
            if (!PracticeOverlayOpen && Raylib.IsKeyPressed(KeyboardKey.Up) && curIdx > 0)
            {
                selected = filtered[curIdx - 1];
                SelectPracticeSkill(selected);
                ScrollPracticeRowIntoView(curIdx - 1, filtered.Count);
            }

            Vector2 mouse = Raylib.GetMousePosition();
            if (!PracticeOverlayOpen && Raylib.CheckCollisionPointRec(mouse, listPanel))
            {
                float wheel = Raylib.GetMouseWheelMove();
                if (Math.Abs(wheel) > 0.01f)
                    practiceScrollTarget = Math.Clamp(practiceScrollTarget - wheel * 65f, 0f, maxScroll);
            }
            practiceScrollTarget = Math.Clamp(practiceScrollTarget, 0f, maxScroll);
            practiceScrollY = Ease.Damp(practiceScrollY, practiceScrollTarget, 12f, dt);

            Raylib.BeginScissorMode((int)listInner.X, (int)listInner.Y, (int)listInner.Width, (int)listInner.Height);
            float drawW = maxScroll > 1f ? listInner.Width - 16f : listInner.Width;

            for (int i = 0; i < filtered.Count; i++)
            {
                var skill = filtered[i];
                float ry = listInner.Y + i * (rowH + rowGap) - practiceScrollY;
                if (ry + rowH < listInner.Y - 10 || ry > listInner.Y + listInner.Height + 10) continue;

                var rowRect = new Rectangle(listInner.X, ry, drawW, rowH);
                bool isSel = skill.Id == selected.Id;
                bool isRec = IsSkillRecommended(skill.Id);
                bool hover = !PracticeOverlayOpen && Raylib.CheckCollisionPointRec(mouse, listInner) && Raylib.CheckCollisionPointRec(mouse, rowRect);

                Color fill = isSel ? Theme.WithAlpha(Theme.Accent, 0.24f)
                           : hover ? Theme.WithAlpha(Color.White, 0.08f)
                           : new Color(20, 22, 36, 210);
                Color border = isSel ? Theme.Accent
                             : isRec ? Theme.WithAlpha(Theme.Gold, 0.7f)
                             : Theme.WithAlpha(Theme.TextFaint, 0.22f);

                Raylib.DrawRectangleRounded(rowRect, 0.16f, 8, fill);
                Raylib.DrawRectangleRoundedLinesEx(rowRect, 0.16f, 8, isSel ? 2.5f : 1.5f, border);

                if (isRec)
                    Raylib.DrawRectangleRounded(new Rectangle(rowRect.X + 4, rowRect.Y + 10, 6, rowRect.Height - 20), 0.5f, 4, Theme.Gold);

                float tx = rowRect.X + (isRec ? 22 : 16);
                string titleText = Ui.Fit(skill.Name, drawW - (isRec ? 350 : 210), 28);
                Ui.Text(titleText, tx, rowRect.Y + 14, 28, isSel ? Color.White : Theme.Text);

                if (isRec)
                {
                    float titleW = Ui.Measure(titleText, 28).X;
                    var badge = new Rectangle(tx + titleW + 14, rowRect.Y + 15, 138, 26);
                    Raylib.DrawRectangleRounded(badge, 0.5f, 6, Theme.Gold);
                    Ui.TextCentered("RECOMMENDED", badge.X + badge.Width / 2f, badge.Y + 4, 18, Theme.Background, Ui.Body);
                }

                string sub = $"{CategoryDisplayName(skill.Category)}{(IsGuided(skill) ? "   /   GUIDED" : "")}   /   {HandModeDisplayName(skill.HandMode)}   /   {PitchLabel(skill.MinPitch)}-{PitchLabel(skill.MaxPitch)}";
                Ui.Text(sub, tx, rowRect.Y + 49, 20, Theme.TextDim, Ui.Body);

                // Right mastery / struggle summary
                if (IsGuided(skill))
                {
                    string stamp = guidedBests.TryGetValue(skill.Id, out int best) ? $"Best {best:N0}" : "NEW";
                    Ui.TextRight(stamp, rowRect.X + rowRect.Width - 18, rowRect.Y + 29, 22, Theme.Perfect, Ui.Body);
                }
                else if (skillStats.TryGetValue(skill.Id, out var st) && st.DrillsCompleted > 0)
                {
                    string bestStr = $"{st.BestAccuracy:0}% @ {(st.BestBpm > 0 ? st.BestBpm : skill.DefaultBpm)} BPM";
                    Ui.TextRight(bestStr, rowRect.X + rowRect.Width - 18, rowRect.Y + 18, 22, RankColor(RankFor(st.BestAccuracy)), Ui.Body);
                    if (isRec)
                        Ui.TextRight($"Struggle: {(int)(st.Struggle * 100)}%", rowRect.X + rowRect.Width - 18, rowRect.Y + 48, 18, Theme.Gold, Ui.Body);
                }
                else if (isRec && skillStats.TryGetValue(skill.Id, out var recSt))
                {
                    Ui.TextRight($"Suggested: {SuggestedBpmFor(skill)} BPM", rowRect.X + rowRect.Width - 18, rowRect.Y + 18, 21, Theme.Gold, Ui.Body);
                    Ui.TextRight($"Struggle: {(int)(recSt.Struggle * 100)}%", rowRect.X + rowRect.Width - 18, rowRect.Y + 48, 18, Theme.TextDim, Ui.Body);
                }
                else
                {
                    Ui.TextRight("NEW", rowRect.X + rowRect.Width - 18, rowRect.Y + 29, 22, Theme.TextFaint, Ui.Body);
                }

                if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left))
                {
                    Raylib.PlaySound(sfxButtonRegular);
                    selected = skill;
                    SelectPracticeSkill(skill);
                }
            }

            // Scrollbar
            if (maxScroll > 1f)
            {
                float trackX = listInner.X + listInner.Width - 8;
                Raylib.DrawRectangleRounded(new Rectangle(trackX, listInner.Y, 6, listInner.Height), 1f, 4, new Color(255, 255, 255, 25));
                float thumbH = Math.Max(36f, listInner.Height * (listInner.Height / (contentH + 8f)));
                float thumbY = listInner.Y + (practiceScrollY / maxScroll) * (listInner.Height - thumbH);
                Raylib.DrawRectangleRounded(new Rectangle(trackX, thumbY, 6, thumbH), 1f, 4, Theme.WithAlpha(Theme.Accent, 0.8f));
            }
            Raylib.EndScissorMode();

            // =================================================================
            //  4. RIGHT COLUMN: DRILL SETUP CARD
            // =================================================================
            var setupPanel = new Rectangle(rightX, topY, rightW, screenHeight - topY - bottomMargin);
            Ui.Panel(setupPanel);

            bool guided = IsGuided(selected);
            if (guided)
                DrawGuidedSetup(selected, setupPanel);
            else
            {
                float sx = setupPanel.X + 34;
                float sw = setupPanel.Width - 68;
                float sy = setupPanel.Y + 28;

                Ui.Text($"{CategoryDisplayName(selected.Category)}   /   {HandModeDisplayName(selected.HandMode).ToUpper()}", sx, sy, 22, Theme.Accent);
                sy += 30;

                Ui.Text(Ui.Fit(selected.Name, sw, 40), sx, sy, 40, Theme.Text);
                sy += 54;

                foreach (var line in Wrap(selected.Description, sw, 22, Ui.Body))
                {
                    Ui.Text(line, sx, sy, 22, Theme.TextDim, Ui.Body);
                    sy += 27;
                }
                sy += 12;

                // Spec badges
                string rangeBadge = $"Range: {PitchLabel(selected.MinPitch)} - {PitchLabel(selected.MaxPitch)}";
                string keyBadge = practiceRandomKey ? "Key: Random" : selected.AllowedKeySigs.Length > 1 ? "Key: Auto" : "Key: C Major";
                DrawSetupBadge(sx, sy, rangeBadge, Theme.Perfect);
                DrawSetupBadge(sx + Ui.Measure(rangeBadge, 20, Ui.Body).X + 34, sy, keyBadge, Theme.TextDim);
                sy += 46;

                // Recommendation / Personal Best status box
                bool selRec = IsSkillRecommended(selected.Id);
                var statusBox = new Rectangle(sx, sy, sw, 56);
                Raylib.DrawRectangleRounded(statusBox, 0.22f, 8, selRec ? Theme.WithAlpha(Theme.Gold, 0.14f) : new Color(18, 20, 34, 210));
                Raylib.DrawRectangleRoundedLinesEx(statusBox, 0.22f, 8, 1.5f, selRec ? Theme.Gold : Theme.WithAlpha(Theme.TextFaint, 0.25f));
                if (selRec && skillStats.TryGetValue(selected.Id, out var recStat))
                {
                    Ui.Text($"RECOMMENDED  /  Aim for 85%+ consistently ({(int)(recStat.Struggle * 100)}% struggle)",
                        statusBox.X + 16, statusBox.Y + 17, 20, Theme.Gold, Ui.Body);
                }
                else if (skillStats.TryGetValue(selected.Id, out var bestStat) && bestStat.DrillsCompleted > 0)
                {
                    Ui.Text($"PERSONAL BEST:  {bestStat.BestAccuracy:0.0}%  @  {(bestStat.BestBpm > 0 ? bestStat.BestBpm : selected.DefaultBpm)} BPM   ({bestStat.DrillsCompleted} drills)",
                        statusBox.X + 16, statusBox.Y + 17, 20, Theme.Good, Ui.Body);
                }
                else
                {
                    Ui.Text("Not attempted yet   /   No-fail Tempo Mode", statusBox.X + 16, statusBox.Y + 17, 20, Theme.TextDim, Ui.Body);
                }
                sy += 74;

                Raylib.DrawLineEx(new Vector2(sx, sy), new Vector2(sx + sw, sy), 1.5f, Theme.WithAlpha(Theme.TextFaint, 0.25f));
                sy += 24;

                // --- TEMPO (BPM) ---
                if (!PracticeOverlayOpen && Raylib.IsKeyPressed(KeyboardKey.Left)) practiceSelectedBpm = Math.Max(selected.MinBpm, practiceSelectedBpm - 5);
                if (!PracticeOverlayOpen && Raylib.IsKeyPressed(KeyboardKey.Right)) practiceSelectedBpm = Math.Min(selected.MaxBpm, practiceSelectedBpm + 5);

                Ui.Text("TEMPO", sx, sy + 12, 24, Theme.TextDim, Ui.Body);
                if (Ui.Button(new Rectangle(sx + sw - 246, sy, 62, 48), "-", practiceSelectedBpm > selected.MinBpm, 30, "pr_bpm_down"))
                    practiceSelectedBpm = Math.Max(selected.MinBpm, practiceSelectedBpm - 5);
                Ui.TextCentered($"{practiceSelectedBpm} BPM", sx + sw - 123, sy + 11, 28, Theme.Text);
                if (Ui.Button(new Rectangle(sx + sw - 62, sy, 62, 48), "+", practiceSelectedBpm < selected.MaxBpm, 30, "pr_bpm_up"))
                    practiceSelectedBpm = Math.Min(selected.MaxBpm, practiceSelectedBpm + 5);
                sy += 68;

                // --- LENGTH (8 / 16 / 24 / 48 bars) ---
                Ui.Text("LENGTH", sx, sy + 12, 24, Theme.TextDim, Ui.Body);
                int[] barOpts = { 8, 16, 24, 48 };
                float optW = 70f, optGap = 8f;
                float optStartX = sx + sw - (optW * barOpts.Length + optGap * (barOpts.Length - 1));
                for (int b = 0; b < barOpts.Length; b++)
                {
                    var r = new Rectangle(optStartX + b * (optW + optGap), sy, optW, 46);
                    bool active = practiceSelectedBars == barOpts[b];
                    if (DrawSegmentPill(r, $"{barOpts[b]}", active)) practiceSelectedBars = barOpts[b];
                }
                sy += 66;

                // --- KEY SIGNATURE ---
                Ui.Text("KEY SIG", sx, sy + 12, 24, Theme.TextDim, Ui.Body);
                float keyW = 120f;
                if (DrawSegmentPill(new Rectangle(sx + sw - keyW * 2 - 8, sy, keyW, 46), "Default", !practiceRandomKey))
                    practiceRandomKey = false;
                if (DrawSegmentPill(new Rectangle(sx + sw - keyW, sy, keyW, 46), "Random", practiceRandomKey))
                    practiceRandomKey = true;
                sy += 66;

                // --- BACKING TRACK (Groove / Click / Off) ---
                Ui.Text("BACKING", sx, sy + 12, 24, Theme.TextDim, Ui.Body);
                string[] backLabels = { "Groove", "Click", "Off" };
                float bW = 86f, bGap = 8f;
                float bStartX = sx + sw - (bW * 3 + bGap * 2);
                for (int m = 0; m < 3; m++)
                {
                    if (DrawSegmentPill(new Rectangle(bStartX + m * (bW + bGap), sy, bW, 46), backLabels[m], (int)practiceBackingMode == m))
                        practiceBackingMode = (PracticeBackingMode)m;
                }

                #if DEV_TOOLS
                    if (Ui.Button(new Rectangle(sx, setupPanel.Y + setupPanel.Height - 156f, sw, 54f), "Audition Loop (DEV)", true, 24, "pr_audition"))
                    {
                        showAuditionPanel = true;
                        GenerateAndPlayAuditionLoop(selected, practiceSelectedBpm, auditionBars, practiceRandomKey);
                    }
                #endif

                // --- START DRILL ---
                if (Ui.Button(new Rectangle(sx, setupPanel.Y + setupPanel.Height - 86, sw, 64), "START DRILL", true, 32, "pr_start")
                    || (!PracticeOverlayOpen && Raylib.IsKeyPressed(KeyboardKey.Enter)))
                {
                    var toRun = selected;
                    int runBpm = practiceSelectedBpm, runBars = practiceSelectedBars;
                    bool runRandKey = practiceRandomKey;
                    BeginTransition(() =>
                    {
                        StartPracticeDrill(toRun, runBpm, runBars, runRandKey);
                        SetState(GameState.Playing);
                    });
                }

            }

            // Bottom navigation
            if (Ui.Button(new Rectangle(60, screenHeight - 110, 220, 60), "Back") || (!dismissedAudition && !PracticeOverlayOpen && BackPressed()))
                BeginTransition(() => SetState(GameState.LevelSelect));

            if (!string.IsNullOrEmpty(practiceReturnStoryPath) &&
                Ui.Button(new Rectangle(300, screenHeight - 110, 300, 60), "Back to Story Level", true, 24, "pr_back_story"))
            {
                string storyPath = practiceReturnStoryPath;
                practiceReturnStoryPath = null;
                BeginTransition(() => { StartLevel(storyPath); SetState(GameState.Playing); });
            }
            Ui.MouseBlocked = prevBlock;
            #if DEV_TOOLS
                DrawDevAuditionOverlay(selected, practiceSelectedBpm, practiceRandomKey);
            #endif

            string keysHelp = guided ? "Up/Down drill   Enter instructions   Esc back"
                : "Up/Down drill   Left/Right BPM   Enter start   Esc back";
            float statusWidth = screenWidth - Ui.Measure(keysHelp, 22, Ui.Body).X - 220f;
            DrawFooter(Ui.Fit(MidiInput.Status, statusWidth, 22, Ui.Body) + "   (R to rescan)", keysHelp);
            if (Raylib.IsKeyPressed(KeyboardKey.R)) MidiInput.Restart();
        }

        static void DrawSetupBadge(float x, float y, string text, Color col)
        {
            var m = Ui.Measure(text, 20, Ui.Body);
            var r = new Rectangle(x, y, m.X + 24, 32);
            Raylib.DrawRectangleRounded(r, 0.5f, 8, Theme.WithAlpha(col, 0.14f));
            Raylib.DrawRectangleRoundedLinesEx(r, 0.5f, 8, 1.5f, Theme.WithAlpha(col, 0.55f));
            Ui.Text(text, r.X + 12, r.Y + 5, 20, col, Ui.Body);
        }

        static bool DrawSegmentPill(Rectangle r, string label, bool active)
        {
            bool hover = !(Ui.MouseBlocked?.Invoke(Raylib.GetMousePosition()) ?? false) && Raylib.CheckCollisionPointRec(Raylib.GetMousePosition(), r);
            Color fill = active ? Theme.Accent : hover ? Theme.WithAlpha(Theme.Accent, 0.25f) : new Color(22, 24, 40, 220);
            Color border = active ? Theme.Accent : hover ? Color.White : Theme.WithAlpha(Theme.TextFaint, 0.35f);
            Raylib.DrawRectangleRounded(r, 0.28f, 8, fill);
            Raylib.DrawRectangleRoundedLinesEx(r, 0.28f, 8, active ? 2.5f : 1.5f, border);
            Ui.TextCentered(label, r.X + r.Width / 2f, r.Y + 11, 22, active ? Color.White : Theme.TextDim, Ui.Body);
            if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left))
            {
                Raylib.PlaySound(sfxButtonRegular);
                return true;
            }
            return false;
        }
    #if DEV_TOOLS
        static bool showAuditionPanel;

        static void DrawDevAuditionOverlay(PracticeSkill selected, int bpm, bool randomKey)
        {
            if (!showAuditionPanel)
            {
                StopAuditionLoop();
                return;
            }

            UpdateAuditionLoop();

            // Hotkeys: Up = Like All & Next, Down = Dislike All & Next, Space = Next Loop
            if (Raylib.IsKeyPressed(KeyboardKey.Up) && activeArrangement != null)
            {
                RateActiveArrangement(+1, "all");
                auditionLastRatedDelta = 1;
                GenerateAndPlayAuditionLoop(selected, bpm, auditionBars, randomKey);
            }
            else if (Raylib.IsKeyPressed(KeyboardKey.Down) && activeArrangement != null)
            {
                RateActiveArrangement(-1, "all");
                auditionLastRatedDelta = -1;
                GenerateAndPlayAuditionLoop(selected, bpm, auditionBars, randomKey);
            }
            else if (Raylib.IsKeyPressed(KeyboardKey.Space))
            {
                GenerateAndPlayAuditionLoop(selected, bpm, auditionBars, randomKey);
            }

            Raylib.DrawRectangle(0, 0, screenWidth, screenHeight, new Color(4, 6, 12, 175));

            float pw = 760f, ph = 520f;
            var box = new Rectangle((screenWidth - pw) / 2f, (screenHeight - ph) / 2f, pw, ph);
            Ui.Panel(box, 0.1f, 3f);

            float x = box.X + 36f;
            float y = box.Y + 26f;
            float w = pw - 72f;

            Ui.Text("DEV LOOP AUDITION (BANDIT TRAINER)", x, y, 28, Theme.Gold);
            if (Ui.Button(new Rectangle(box.X + pw - 136f, y - 4f, 100f, 40f), "Close", true, 22, "aud_close"))
            {
                showAuditionPanel = false;
                StopAuditionLoop();
                return;
            }

            y += 44f;
            Ui.Text(auditionStatusText, x, y, 20, Theme.TextDim, Ui.Body);
            y += 32f;

            // Loop length (4 or 8 bars) + Play/New Loop button
            if (DrawSegmentPill(new Rectangle(x, y, 90f, 42f), "4 Bars", auditionBars == 4))
            {
                auditionBars = 4;
                GenerateAndPlayAuditionLoop(selected, bpm, auditionBars, randomKey);
            }
            if (DrawSegmentPill(new Rectangle(x + 98f, y, 90f, 42f), "8 Bars", auditionBars == 8))
            {
                auditionBars = 8;
                GenerateAndPlayAuditionLoop(selected, bpm, auditionBars, randomKey);
            }
            if (Ui.Button(new Rectangle(x + 206f, y, 220f, 42f), auditionActive ? "New Loop [Space]" : "Play Loop", true, 20, "aud_new"))
            {
                GenerateAndPlayAuditionLoop(selected, bpm, auditionBars, randomKey);
            }
            if (auditionActive && Ui.Button(new Rectangle(x + 436f, y, 130f, 42f), "Stop", true, 20, "aud_stop"))
            {
                StopAuditionLoop();
                auditionStatusText = "Stopped";
            }

            y += 62f;

            if (activeArrangement != null)
            {
                var a = activeArrangement;
                string band = $"b{a.TempoBand}";
                string chordArmKey  = string.IsNullOrEmpty(a.ChordArmKey) ? $"g:{a.HarmonyGroup}:flavor:{a.FlavorId}" : a.ChordArmKey;
                string grooveArmKey = $"{band}:groove:{a.Groove.Id}";
                string palArmKey    = $"{band}:pal:{a.Palette.Id}";

                Ui.Text($"Progression:  {a.Progression.Name}  \n({a.HarmonyGroup} | {a.FlavorId})", x, y, 22, Theme.Text, Ui.Body);
                Ui.TextRight($"Mean: {ArmScoreSummary(chordArmKey)}", x + w, y + 2, 19, Theme.Gold, Ui.Body);
                y += 50f;

                Ui.Text($"Drum Groove:  {a.Groove.Name} (swing {a.Groove.Swing:0.00})", x, y, 22, Theme.Text, Ui.Body);
                Ui.TextRight($"Mean: {ArmScoreSummary(grooveArmKey)}", x + w, y + 2, 19, Theme.TextDim, Ui.Body);
                y += 34f;

                string chordNote = a.MuteBackingChords ? " [chords muted for drill]" : "";
                Ui.Text($"Synth Palette: {a.Palette.Name} ({a.Palette.BassType} / {a.Palette.PadType}){chordNote}", x, y, 22, Theme.Text, Ui.Body);
                Ui.TextRight($"Mean: {ArmScoreSummary(palArmKey)}", x + w, y + 2, 19, Theme.TextDim, Ui.Body);
                y += 46f;

                // Full-loop quick reward/punish + advance
                float halfW = (w - 16f) / 2f;
                if (Ui.Button(new Rectangle(x, y, halfW, 52f), "Like All + Next [Up]", true, 22, "aud_like_all"))
                {
                    RateActiveArrangement(+1, "all");
                    auditionLastRatedDelta = 1;
                    GenerateAndPlayAuditionLoop(selected, bpm, auditionBars, randomKey);
                }
                if (Ui.Button(new Rectangle(x + halfW + 16f, y, halfW, 52f), "Dislike All + Next [Down]", true, 22, "aud_dislike_all"))
                {
                    RateActiveArrangement(-1, "all");
                    auditionLastRatedDelta = -1;
                    GenerateAndPlayAuditionLoop(selected, bpm, auditionBars, randomKey);
                }
                y += 66f;

                // Granular layer feedback without forcing a skip
                float thirdW = (w - 24f) / 3f;
                if (Ui.Button(new Rectangle(x, y, thirdW, 44f), "+ Chords", true, 20, "aud_c_plus"))
                    RateActiveArrangement(+1, "chords");
                if (Ui.Button(new Rectangle(x + thirdW + 12f, y, thirdW, 44f), "+ Drums", true, 20, "aud_g_plus"))
                    RateActiveArrangement(+1, "groove");
                if (Ui.Button(new Rectangle(x + (thirdW + 12f) * 2f, y, thirdW, 44f), "+ Synth", true, 20, "aud_s_plus"))
                    RateActiveArrangement(+1, "synth");
                y += 52f;

                if (Ui.Button(new Rectangle(x, y, thirdW, 44f), "- Chords", true, 20, "aud_c_minus"))
                    RateActiveArrangement(-1, "chords");
                if (Ui.Button(new Rectangle(x + thirdW + 12f, y, thirdW, 44f), "- Drums", true, 20, "aud_g_minus"))
                    RateActiveArrangement(-1, "groove");
                if (Ui.Button(new Rectangle(x + (thirdW + 12f) * 2f, y, thirdW, 44f), "- Synth", true, 20, "aud_s_minus"))
                    RateActiveArrangement(-1, "synth");
            }
            else
            {
                Ui.Text("Click 'Play Loop' above to generate and audition a backing track.", x, y + 20, 22, Theme.TextDim, Ui.Body);
            }

            if (auditionLastRatedDelta != 0)
            {
                string tag = auditionLastRatedDelta > 0 ? "Saved: Rewarded (+1.0)" : "Saved: Punished (-1.0)";
                Ui.Text(tag, x, box.Y + ph - 36f, 19, auditionLastRatedDelta > 0 ? Theme.Good : Theme.Miss, Ui.Body);
            }
        }
    #endif
    }
}