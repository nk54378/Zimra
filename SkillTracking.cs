// SkillTracking.cs
//
// Replacement for the skill-stat logic in Practice.cs. Same JSON file (skill_stats.json),
// same SkillStat.Struggle field the UI already reads, but:
//   * rates are an exponentially weighted average (no first-sample bias)
//   * confidence fades with real time, so old data stops dominating
//   * ranking is relative to the player's own overall error rate
//   * small samples are pulled toward that baseline instead of using a hard cutoff
//   * one drill can't wipe out a weakness
//
// ---------------------------------------------------------------------------
// HOW TO INSTALL
// 1. In Practice.cs DELETE these (they are replaced below):
//      - const int MinRecommendAttempts, const float RecommendThreshold
//      - class SkillStat
//      - LoadSkillStats()
//      - IsSkillRecommended(), GetRecommendedSkills()
//      - RecordSkillAttempt()
//      - CompletePracticeRun()
//    KEEP: SkillStatsFile, skillStats, SaveSkillStats, GetOrCreateSkillStat,
//          FindPracticeSkill, RecommendedSkillCount, SuggestedBpmFor, storyRunSkills, etc.
// 2. In RecordStorySymbolOutcome add ONE line near the top, after `float err = ...`:
//          RecordOverallAttempt(err);
//    and the same line in RecordStoryZoneOutcome. This feeds the player's baseline.
// 3. Optional: replace string literals like "treble_ledger" with SkillIds.TrebleLedger.
// 4. UI text at ~line 1529 says "Score 85%+ to clear". Clearing now takes a few good drills,
//    so reword it (e.g. "Keep scoring 85%+ to clear").
// ---------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RhythmGameUI
{
    /// <summary>Single source of truth for skill IDs. A typo here is a compile error, not a silent bug.</summary>
    static class SkillIds
    {
        public const string TrebleLandmarks   = "treble_landmarks";
        public const string TrebleFull        = "treble_full";
        public const string TrebleLedger      = "treble_ledger";
        public const string BassBasics        = "bass_basics";
        public const string Accidentals       = "accidentals";
        public const string StepsSkips        = "steps_skips";
        public const string MediumLeaps       = "medium_leaps";
        public const string WideLeaps         = "wide_leaps";
        public const string HarmonicIntervals = "harmonic_intervals";
        public const string MajorMinorTriads  = "major_minor_triads";
        public const string TriadInversions   = "triad_inversions";
        public const string SeventhChords     = "seventh_chords";
        public const string EighthRhythm      = "eighth_rhythm";
        public const string DottedSyncopated  = "dotted_syncopated";
        public const string TwoHandSplit      = "two_hand_split";
    }

    partial class Program
    {
        // =====================================================================
        //  Tuning knobs
        // =====================================================================

        // Per-attempt memory. 0.97 => roughly the last ~30 attempts matter (steady-state weight 1/(1-0.97)).
        const float StatDecayPerAttempt = 0.97f;

        // Real-time fade. After this many days without practice, confidence in a stat halves.
        const float StatHalfLifeDays = 14f;

        // How strongly a skill's rate is pulled toward the player's baseline. Higher = more cautious.
        const float PriorStrength = 10f;

        // Minimum effective attempts before a skill can be recommended (replaces MinRecommendAttempts).
        const float MinRecommendWeight = 6f;

        // Score needed to recommend. See SkillScore: (smoothedRate - baseline) * sqrt(weight).
        const float RecommendScore = 0.5f;

        // Never recommend a skill whose smoothed error rate is below this, however good the player's baseline is.
        const float MinAbsoluteStruggle = 0.12f;

        // Baseline used until the player has enough overall data.
        const float DefaultBaseline = 0.10f;

        // A completed drill counts as this many pseudo-attempts (so one drill can't erase a real weakness).
        const float DrillPseudoAttempts = 6f;

        // Practice accuracy at or above this counts as a clean drill (matches the "85%+ to clear" rule).
        const float DrillCleanAccuracy = 85f;

        // Key under which the all-notes baseline is stored in skill_stats.json.
        const string OverallKey = "__overall";

        // =====================================================================
        //  Persisted stat (JSON-compatible with the old format)
        // =====================================================================
        class SkillStat
        {
            // --- existing fields: unchanged meaning, so old files and the UI keep working ---
            public int Attempts { get; set; }
            public float Struggle { get; set; }          // decayed error rate 0..1 (ErrSum / Weight). UI reads this.
            public float SuggestedBpm { get; set; } = 85f;
            public float BestAccuracy { get; set; }
            public int BestBpm { get; set; }
            public int DrillsCompleted { get; set; }

            // --- new fields (missing in old files => 0, handled by MigrateSkillStats) ---
            public float ErrSum { get; set; }            // decayed sum of error weights
            public float Weight { get; set; }            // decayed number of attempts (confidence)
            public long LastUpdatedUnix { get; set; }    // seconds since epoch of the last sample
        }

        // =====================================================================
        //  Loading + one-time migration of old saves
        // =====================================================================
        static void LoadSkillStats()
        {
            try
            {
                string path = SavePath(SkillStatsFile);
                if (File.Exists(path))
                    skillStats = JsonSerializer.Deserialize<Dictionary<string, SkillStat>>(File.ReadAllText(path))
                        ?? new(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) { Console.WriteLine("[Practice] Could not read skill stats: " + ex.Message); }

            // Re-wrap so lookups stay case-insensitive even if the serializer returned a default comparer.
            skillStats = new Dictionary<string, SkillStat>(skillStats, StringComparer.OrdinalIgnoreCase);
            MigrateSkillStats();
        }

        static void MigrateSkillStats()
        {
            long now = NowUnix();
            foreach (var st in skillStats.Values)
            {
                // Already new-format, or never used.
                if (st.Weight > 0f || st.Attempts <= 0) continue;

                // Old files only had an EMA. Treat it as a mean over up to 12 recent attempts.
                float w = MathF.Min(st.Attempts, 12f);
                st.Weight = w;
                st.ErrSum = st.Struggle * w;
                st.LastUpdatedUnix = now;
            }
        }

        // =====================================================================
        //  Core maths
        // =====================================================================
        static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        /// <summary>1.0 when fresh, 0.5 after one half-life, and so on.</summary>
        static float TimeFade(SkillStat st, long now)
        {
            if (st.LastUpdatedUnix <= 0) return 1f;
            float days = MathF.Max(0f, (now - st.LastUpdatedUnix) / 86400f);
            return MathF.Pow(0.5f, days / StatHalfLifeDays);
        }

        /// <summary>The stat's error sum and weight as they stand right now (time fade applied, nothing mutated).</summary>
        static (float err, float weight) CurrentTotals(SkillStat st, long now)
        {
            float f = TimeFade(st, now);
            return (st.ErrSum * f, st.Weight * f);
        }

        /// <summary>
        /// Adds `count` attempts with error rate `err` (0..1). Existing data fades both by real time
        /// and by the number of attempts being added. Because it is a weighted average, the rate has
        /// no first-sample bias: one attempt gives exactly that attempt's error, many give the mean.
        /// </summary>
        static void AddSample(SkillStat st, float err, float count, long now)
        {
            float keep = TimeFade(st, now) * MathF.Pow(StatDecayPerAttempt, count);
            st.ErrSum = st.ErrSum * keep + err * count;
            st.Weight = st.Weight * keep + count;
            st.Struggle = st.Weight > 0f ? st.ErrSum / st.Weight : 0f;
            st.LastUpdatedUnix = now;
        }

        /// <summary>The player's overall error rate across all notes (not per-skill, so notes aren't double-counted).</summary>
        static float PlayerBaseline(long now)
        {
            if (skillStats.TryGetValue(OverallKey, out var o))
            {
                var (e, n) = CurrentTotals(o, now);
                if (n >= 10f) return e / n;
            }
            return DefaultBaseline;
        }

        /// <summary>
        /// smoothed = (E + k*baseline) / (N + k)   : pulls thin data toward the player's own average
        /// score    = (smoothed - baseline) * sqrt(N) : worse-than-usual AND well-evidenced ranks higher
        /// Negative scores mean the skill is a strength.
        /// </summary>
        static (float score, float smoothed, float weight) EvaluateSkill(SkillStat st, float baseline, long now)
        {
            var (e, n) = CurrentTotals(st, now);
            float smoothed = (e + PriorStrength * baseline) / (n + PriorStrength);
            float score = (smoothed - baseline) * MathF.Sqrt(MathF.Max(n, 0f));
            return (score, smoothed, n);
        }

        // =====================================================================
        //  Recommendations
        // =====================================================================
        static bool IsSkillRecommended(string skillId)
        {
            if (!skillStats.TryGetValue(skillId, out var st)) return false;
            long now = NowUnix();
            var ev = EvaluateSkill(st, PlayerBaseline(now), now);
            return ev.weight >= MinRecommendWeight
                && ev.smoothed >= MinAbsoluteStruggle
                && ev.score >= RecommendScore;
        }

        static List<PracticeSkill> GetRecommendedSkills()
        {
            long now = NowUnix();
            float baseline = PlayerBaseline(now);
            return PracticeSkills
                .Where(s => IsSkillRecommended(s.Id))
                .OrderByDescending(s => EvaluateSkill(skillStats[s.Id], baseline, now).score)
                .ToList();
        }

        // =====================================================================
        //  Recording
        // =====================================================================

        /// <summary>Call once per judged note/zone (NOT per skill) so the baseline counts each note once.</summary>
        static void RecordOverallAttempt(float errorWeight)
        {
            if (isPracticeRun || autoplay || editor.IsOpen) return;

            if (!skillStats.TryGetValue(OverallKey, out var o))
                skillStats[OverallKey] = o = new SkillStat();
            o.Attempts++;
            AddSample(o, errorWeight, 1f, NowUnix());
        }

        static void RecordSkillAttempt(string skillId, float errorWeight)
        {
            if (isPracticeRun || autoplay || editor.IsOpen) return;

            float sectionBpm = CurrentChartBpm();
            float targetPracticeBpm = Math.Clamp(sectionBpm * 0.82f, 65f, 130f);

            var stat = GetOrCreateSkillStat(skillId);
            stat.Attempts++;
            AddSample(stat, errorWeight, 1f, NowUnix());
            if (errorWeight >= 0.35f)
                stat.SuggestedBpm = stat.SuggestedBpm * 0.75f + targetPracticeBpm * 0.25f;

            storyRunSkills.TryGetValue(skillId, out var run);
            storyRunSkills[skillId] = (run.attempts + 1, run.errorSum + errorWeight, run.bpmSum + targetPracticeBpm);
        }

        static void CompletePracticeRun(float accuracy)
        {
            var stat = GetOrCreateSkillStat(activePracticeSkill.Id);
            bool wasRec = IsSkillRecommended(activePracticeSkill.Id);

            stat.DrillsCompleted++;
            resultNewBest = false;
            if (accuracy > stat.BestAccuracy + 0.01f || (accuracy >= 85f && activePracticeBpm > stat.BestBpm))
            {
                if (accuracy > stat.BestAccuracy) stat.BestAccuracy = accuracy;
                if (accuracy >= 85f && activePracticeBpm > stat.BestBpm) stat.BestBpm = activePracticeBpm;
                resultNewBest = true;
            }

            // A drill is worth a handful of pseudo-attempts. >= 85% counts as clean (0 error);
            // below that the error rate grows toward 1 as accuracy falls. Several good drills clear a
            // weakness; a single lucky one only nudges it.
            float drillErr = accuracy >= DrillCleanAccuracy
                ? 0f
                : Math.Clamp((DrillCleanAccuracy - accuracy) / DrillCleanAccuracy, 0f, 1f);
            AddSample(stat, drillErr, DrillPseudoAttempts, NowUnix());

            resultClearedRecommendation = wasRec && !IsSkillRecommended(activePracticeSkill.Id);
            SaveSkillStats();
        }

        // =====================================================================
        //  Debug helper for tuning (call from a debug key or after a level)
        // =====================================================================
        static void DumpSkillScores()
        {
            long now = NowUnix();
            float baseline = PlayerBaseline(now);
            Console.WriteLine($"[Skills] baseline error rate = {baseline:0.000}");
            Console.WriteLine("  skill                 weight  rate   smooth  score   rec");

            foreach (var s in PracticeSkills)
            {
                if (!skillStats.TryGetValue(s.Id, out var st)) continue;
                var (e, n) = CurrentTotals(st, now);
                var ev = EvaluateSkill(st, baseline, now);
                float rate = n > 0f ? e / n : 0f;
                Console.WriteLine($"  {s.Id,-20} {n,7:0.0}  {rate,5:0.00}  {ev.smoothed,6:0.00}  {ev.score,6:0.00}   {(IsSkillRecommended(s.Id) ? "YES" : "")}");
            }
        }
    }
}
