using System;
using System.Collections.Generic;
using System.Linq;

namespace RhythmGameUI
{
    enum MelodyStyle { Classical, Jazz, Edm }

    record MelodyNoteEvent(long StartTick, long DurTicks, int Midi);

    record MelodyConfig(
        Func<int, List<int>> PoolForBar,
        int RhythmTier,                  // 0 = quarters/halves, 1 = +beamed eighths, 2 = +dotted/syncopated/ties
        int[] AllowedSteps,              // Allowed scale-degree moves (e.g. { 1, 2 } or { 1, 2, 3 })
        bool AllowRepeats = false,
        bool AllowBarlineTies = false,
        HashSet<int>? AnchorPitches = null, // Pitches the drill is about (landmarks, ledger notes...) - favoured on strong beats
        double AnchorWeight = 3.5,
        bool StrictSteps = false,        // Every move must be one of AllowedSteps (Steps & Skips drill)
        int[]? PairedLeaps = null,       // Interval drills: notes come in pairs, the 2nd note leaps by one of these
        double CoverageWeight = 1.0,     // How hard the line tries to visit every note of the drill's range
        double Density = 0.5);           // 0 = long notes, 1 = busy

    partial class Program
    {
        record MotifSlot(long TickIn2Bars, long DurTicks, bool PairSecond = false);

        // Rhythms (and contour hints) learned from reference tracks by harvest_audio.py, keyed by groove style
        record HarvestedMotif(string Style, string Source, (int Start16, int Len16)[] Slots, int[] Semis);
        static readonly List<HarvestedMotif> harvestedMelodies = new();

        static MelodyStyle MelodyStyleFor(DrillArrangement arr, Random rng)
        {
            string pid = arr.Progression.Id;
            string gStyle = GrooveStyleId(arr.Groove);

            if (pid.Contains("canon") || pid.Contains("baroque") || pid.Contains("la_folia")
                || pid.Contains("passamezzo") || pid.Contains("classical") || pid.Contains("deceptive")
                || pid.Contains("romantic"))
                return MelodyStyle.Classical;

            // Lyrical, stepwise lines for the airy acoustic genres
            if (gStyle is "ambient_cinematic" or "bedroom_pop")
                return MelodyStyle.Classical;

            if (gStyle is "chill_lofi" or "ukg_2step" or "amapiano" or "neo_soul" or "bossa_nova" or "boom_bap" or "funk_pocket" or "chill_ukg"
                || pid.Contains("autumn") || pid.Contains("rhythm_turn")
                || pid.Contains("tritone") || pid.Contains("backdoor"))
                return MelodyStyle.Jazz;

            if (gStyle is "dembow" or "bass_house" or "hardstyle" or "deep_dubstep" or "afrobeats" or "prog_house" or "edm_4otfloor" or "hard_4floor"
                or "riddim_liquid" or "liquid_half" or "adv_halftime" or "dnb_liquid"
                || IsElectronicPalette(arr.Palette))
                return MelodyStyle.Edm;

            return rng.NextDouble() < 0.65 ? MelodyStyle.Classical : MelodyStyle.Edm;
        }

        // Hand-written 2-bar motifs (480 TPQ, bar 0 = 0..1920, bar 1 = 1920..3840). Mixed in with the
        // procedural rhythms below so that every drill still has some familiar, idiomatic shapes.
        static MotifSlot[][] MotifsFor(MelodyStyle style, int tier)
        {
            var baseLib = (style, Math.Clamp(tier, 0, 2)) switch
            {
            (MelodyStyle.Classical, 0) => new[]
            {
                new[] { new MotifSlot(0,480), new MotifSlot(480,480), new MotifSlot(960,480), new MotifSlot(1440,480),
                        new MotifSlot(1920,960), new MotifSlot(2880,480) },
                new[] { new MotifSlot(0,480), new MotifSlot(480,480), new MotifSlot(960,960),
                        new MotifSlot(1920,960) },
                new[] { new MotifSlot(480,480), new MotifSlot(960,480), new MotifSlot(1440,480),
                        new MotifSlot(1920,480), new MotifSlot(2400,960) },
            },
            (MelodyStyle.Jazz, 0) => new[]
            {
                new[] { new MotifSlot(480,480), new MotifSlot(960,480), new MotifSlot(1440,480),
                        new MotifSlot(1920,960) },
                new[] { new MotifSlot(960,480), new MotifSlot(1440,480),
                        new MotifSlot(1920,480), new MotifSlot(2400,480), new MotifSlot(2880,480) },
            },
            (MelodyStyle.Edm, 0) => new[]
            {
                new[] { new MotifSlot(0,480), new MotifSlot(480,480), new MotifSlot(960,960),
                        new MotifSlot(2400,480), new MotifSlot(2880,960) },
                new[] { new MotifSlot(0,480), new MotifSlot(480,480), new MotifSlot(960,480),
                        new MotifSlot(1920,480), new MotifSlot(2400,960) },
            },
            (MelodyStyle.Classical, 1) => new[]
            {
                new[] { new MotifSlot(0,480), new MotifSlot(480,240), new MotifSlot(720,240), new MotifSlot(960,480), new MotifSlot(1440,480),
                        new MotifSlot(1920,480), new MotifSlot(2400,240), new MotifSlot(2640,240), new MotifSlot(2880,960) },
                new[] { new MotifSlot(0,240), new MotifSlot(240,240), new MotifSlot(480,480), new MotifSlot(960,240), new MotifSlot(1200,240), new MotifSlot(1440,480),
                        new MotifSlot(1920,960), new MotifSlot(2880,480) },
                new[] { new MotifSlot(0,480), new MotifSlot(480,480), new MotifSlot(960,240), new MotifSlot(1200,240), new MotifSlot(1440,240), new MotifSlot(1680,240),
                        new MotifSlot(1920,480), new MotifSlot(2400,480), new MotifSlot(2880,960) },
            },
            (MelodyStyle.Jazz, 1) => new[]
            {
                new[] { new MotifSlot(480,240), new MotifSlot(720,240), new MotifSlot(960,480), new MotifSlot(1440,240), new MotifSlot(1680,240),
                        new MotifSlot(1920,480), new MotifSlot(2400,480), new MotifSlot(2880,480) },
                new[] { new MotifSlot(0,480), new MotifSlot(960,240), new MotifSlot(1200,240), new MotifSlot(1440,240), new MotifSlot(1680,240),
                        new MotifSlot(1920,480), new MotifSlot(2400,240), new MotifSlot(2640,240), new MotifSlot(2880,960) },
            },
            (MelodyStyle.Edm, 1) => new[]
            {
                new[] { new MotifSlot(0,240), new MotifSlot(240,240), new MotifSlot(480,480), new MotifSlot(960,240), new MotifSlot(1200,240), new MotifSlot(1440,480),
                        new MotifSlot(1920,480), new MotifSlot(2400,240), new MotifSlot(2640,240), new MotifSlot(2880,480) },
                new[] { new MotifSlot(0,480), new MotifSlot(480,240), new MotifSlot(720,240), new MotifSlot(960,480),
                        new MotifSlot(1920,240), new MotifSlot(2160,240), new MotifSlot(2400,240), new MotifSlot(2640,240), new MotifSlot(2880,960) },
            },
            (MelodyStyle.Classical, _) => new[]
            {
                new[] { new MotifSlot(0,720), new MotifSlot(720,240), new MotifSlot(960,480), new MotifSlot(1440,480),
                        new MotifSlot(1920,720), new MotifSlot(2640,240), new MotifSlot(2880,960) },
                new[] { new MotifSlot(0,480), new MotifSlot(480,720), new MotifSlot(1200,240), new MotifSlot(1440,480),
                        new MotifSlot(1920,720), new MotifSlot(2640,240), new MotifSlot(2880,480), new MotifSlot(3360,480) },
            },
            (MelodyStyle.Jazz, _) => new[]
            {
                new[] { new MotifSlot(240,480), new MotifSlot(720,240), new MotifSlot(960,480), new MotifSlot(1440,480),
                        new MotifSlot(1920,720), new MotifSlot(2640,240), new MotifSlot(2880,480), new MotifSlot(3360,480) },
                new[] { new MotifSlot(0,720), new MotifSlot(720,240), new MotifSlot(960,240), new MotifSlot(1200,480), new MotifSlot(1680,240),
                        new MotifSlot(1920,480), new MotifSlot(2400,720), new MotifSlot(3120,240), new MotifSlot(3360,480) },
            },
            _ => new[]
            {
                new[] { new MotifSlot(0,720), new MotifSlot(720,240), new MotifSlot(960,720), new MotifSlot(1680,240),
                        new MotifSlot(1920,720), new MotifSlot(2640,240), new MotifSlot(2880,480), new MotifSlot(3360,480) },
                new[] { new MotifSlot(0,240), new MotifSlot(240,480), new MotifSlot(720,240), new MotifSlot(960,480), new MotifSlot(1440,480),
                        new MotifSlot(1920,720), new MotifSlot(2640,240), new MotifSlot(2880,960) },
            },
            };

            // Extra hand-written motifs for more rhythmic variety. Same tier rules as the originals:
            // tier 0 = quarter/half grid only, tier 1 = + straight eighths, tier 2 = + dotted/syncopated.
            var extra = (style, Math.Clamp(tier, 0, 2)) switch
            {
                (MelodyStyle.Classical, 0) => new[]
                {
                    new[] { new MotifSlot(0,960), new MotifSlot(960,480), new MotifSlot(1440,480),
                            new MotifSlot(1920,480), new MotifSlot(2400,480), new MotifSlot(2880,960) },
                    new[] { new MotifSlot(0,480), new MotifSlot(480,960), new MotifSlot(1440,480),
                            new MotifSlot(1920,960), new MotifSlot(2880,480), new MotifSlot(3360,480) },
                },
                (MelodyStyle.Jazz, 0) => new[]
                {
                    new[] { new MotifSlot(480,480), new MotifSlot(960,960),
                            new MotifSlot(1920,480), new MotifSlot(2400,480), new MotifSlot(2880,960) },
                    new[] { new MotifSlot(0,960), new MotifSlot(960,480), new MotifSlot(1440,480),
                            new MotifSlot(1920,480), new MotifSlot(2400,960) },
                },
                (MelodyStyle.Edm, 0) => new[]
                {
                    new[] { new MotifSlot(0,480), new MotifSlot(480,480), new MotifSlot(960,480), new MotifSlot(1440,480),
                            new MotifSlot(1920,960), new MotifSlot(2880,960) }, // four-on-the-floor walk into a held drop note
                    new[] { new MotifSlot(0,960), new MotifSlot(960,960),
                            new MotifSlot(1920,480), new MotifSlot(2400,480), new MotifSlot(2880,480), new MotifSlot(3360,480) },
                },
                (MelodyStyle.Classical, 1) => new[]
                {
                    new[] { new MotifSlot(0,240), new MotifSlot(240,240), new MotifSlot(480,240), new MotifSlot(720,240),
                            new MotifSlot(960,480), new MotifSlot(1440,480),
                            new MotifSlot(1920,240), new MotifSlot(2160,240), new MotifSlot(2400,240), new MotifSlot(2640,240),
                            new MotifSlot(2880,960) }, // running eighths answering a held note
                    new[] { new MotifSlot(0,480), new MotifSlot(480,240), new MotifSlot(720,240), new MotifSlot(960,480),
                            new MotifSlot(1440,240), new MotifSlot(1680,240),
                            new MotifSlot(1920,480), new MotifSlot(2400,480), new MotifSlot(2880,240), new MotifSlot(3120,240), new MotifSlot(3360,480) },
                },
                (MelodyStyle.Jazz, 1) => new[]
                {
                    new[] { new MotifSlot(0,480), new MotifSlot(480,240), new MotifSlot(720,240), new MotifSlot(960,240), new MotifSlot(1200,240),
                            new MotifSlot(1440,480),
                            new MotifSlot(1920,480), new MotifSlot(2400,240), new MotifSlot(2640,240), new MotifSlot(2880,480), new MotifSlot(3360,480) },
                    new[] { new MotifSlot(0,240), new MotifSlot(240,240), new MotifSlot(480,480), new MotifSlot(960,480),
                            new MotifSlot(1440,240), new MotifSlot(1680,240),
                            new MotifSlot(1920,240), new MotifSlot(2160,240), new MotifSlot(2400,480), new MotifSlot(2880,960) },
                },
                (MelodyStyle.Edm, 1) => new[]
                {
                    new[] { new MotifSlot(0,240), new MotifSlot(240,240), new MotifSlot(480,480), new MotifSlot(960,240), new MotifSlot(1200,240),
                            new MotifSlot(1440,240), new MotifSlot(1680,240),
                            new MotifSlot(1920,480), new MotifSlot(2400,480), new MotifSlot(2880,480), new MotifSlot(3360,480) },
                    new[] { new MotifSlot(0,480), new MotifSlot(480,480), new MotifSlot(960,240), new MotifSlot(1200,240), new MotifSlot(1440,480),
                            new MotifSlot(1920,240), new MotifSlot(2160,240), new MotifSlot(2400,240), new MotifSlot(2640,240),
                            new MotifSlot(2880,480), new MotifSlot(3360,480) },
                },
                (MelodyStyle.Classical, _) => new[]
                {
                    new[] { new MotifSlot(0,720), new MotifSlot(720,240), new MotifSlot(960,480), new MotifSlot(1440,480),
                            new MotifSlot(1920,720), new MotifSlot(2640,240), new MotifSlot(2880,720), new MotifSlot(3600,240) }, // dotted-lilt answer
                    new[] { new MotifSlot(240,480), new MotifSlot(720,240), new MotifSlot(960,480), new MotifSlot(1440,480),
                            new MotifSlot(1920,720), new MotifSlot(2640,240), new MotifSlot(2880,480), new MotifSlot(3360,480) }, // off-beat entry
                },
                (MelodyStyle.Jazz, _) => new[]
                {
                    new[] { new MotifSlot(240,480), new MotifSlot(720,240), new MotifSlot(960,480), new MotifSlot(1440,240), new MotifSlot(1680,240),
                            new MotifSlot(1920,480), new MotifSlot(2400,720), new MotifSlot(3120,240), new MotifSlot(3360,480) },
                    new[] { new MotifSlot(0,720), new MotifSlot(720,720), new MotifSlot(1440,480),
                            new MotifSlot(1920,240), new MotifSlot(2160,480), new MotifSlot(2640,240), new MotifSlot(2880,720), new MotifSlot(3600,240) },
                },
                _ => new[]
                {
                    new[] { new MotifSlot(0,480), new MotifSlot(480,240), new MotifSlot(720,720), new MotifSlot(1440,480),
                            new MotifSlot(1920,240), new MotifSlot(2160,240), new MotifSlot(2400,720), new MotifSlot(3120,240), new MotifSlot(3360,480) },
                    new[] { new MotifSlot(0,720), new MotifSlot(720,240), new MotifSlot(960,240), new MotifSlot(1200,480),
                            new MotifSlot(1680,240), new MotifSlot(1920,480), new MotifSlot(2400,240), new MotifSlot(2640,720), new MotifSlot(3360,480) },
                },
            };
            return baseLib.Concat(extra).ToArray();
        }

        // =====================================================================
        //  Rhythm generation
        // =====================================================================
        const int MelTpq = 480;
        const int MelBar = MelTpq * 4;
        const int MelPhrase = MelBar * 2;

        static T WeightedPick<T>(IList<(T item, double w)> opts, Random rng)
        {
            double total = 0;
            foreach (var o in opts) total += Math.Max(0, o.w);
            if (total <= 0) return opts[0].item;
            double r = rng.NextDouble() * total;
            foreach (var o in opts)
            {
                r -= Math.Max(0, o.w);
                if (r <= 0) return o.item;
            }
            return opts[^1].item;
        }

        /// One bar of rhythm built from idiomatic cells. Negative values are rests.
        /// cadence: 0 = none, 1 = phrase end (longer last note), 2 = strong cadence.
        static List<(long t, long d)> GenBarRhythm(int tier, double density, int cadence, bool tieIn, bool tieOut, Random rng)
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                var notes = new List<(long t, long d)>();
                long pos = tieIn ? MelTpq : 0;
                long end = tieOut ? MelBar - MelTpq : MelBar;
                bool hasEighths = false, hasDotted = false;

                while (pos < end)
                {
                    long rem = end - pos;
                    var opts = new List<(long[] cell, double w)>();
                    bool barStart = pos == 0;
                    bool cadenceZone = cadence > 0 && !tieOut && pos >= MelTpq * 2;

                    if (cadenceZone)
                    {
                        // Let the phrase breathe: land on a long note (sometimes followed by a short rest)
                        if (rem == MelTpq * 2) { opts.Add((new long[] { 960 }, 3.0 + cadence)); opts.Add((new long[] { 480, -480 }, 0.9)); opts.Add((new long[] { 480, 480 }, cadence == 2 ? 0.2 : 0.8)); }
                        else if (rem == MelTpq) { opts.Add((new long[] { 480 }, 1.0)); }
                        else opts.Add((new long[] { rem }, 1.0));
                        if (tier >= 1 && rem == 960 && cadence < 2) opts.Add((new long[] { 240, 240, 480 }, 0.6));
                    }
                    else
                    {
                        opts.Add((new long[] { 480 }, 1.0 + density));
                        if (rem >= 960) opts.Add((new long[] { 960 }, 1.25 - density * 0.85));
                        if (barStart && rem >= 1440 && cadence > 0) opts.Add((new long[] { 1440 }, 0.35 * (1 - density)));
                        if (barStart && rem == MelBar && cadence == 2) opts.Add((new long[] { 1920 }, 0.35));
                        if (barStart && !tieIn) opts.Add((new long[] { -480 }, 0.10)); // pickup breath
                        if (tier >= 1)
                        {
                            opts.Add((new long[] { 240, 240 }, 1.1 + density));
                            if (rem >= 960) opts.Add((new long[] { 240, 240, 240, 240 }, 0.35 + density * 0.4));
                            if (rem >= 960) opts.Add((new long[] { 240, 240, 480 }, 0.6));
                            if (rem >= 960) opts.Add((new long[] { 480, 240, 240 }, 0.5));
                        }
                        if (tier >= 2)
                        {
                            if (rem >= 960) opts.Add((new long[] { 720, 240 }, 1.2));               // dotted crotchet + quaver
                            if (rem >= 960) opts.Add((new long[] { 240, 480, 240 }, 1.0));          // syncopation
                            opts.Add((new long[] { -240, 240 }, 0.35));                             // off-beat entry
                            if (rem >= 960 && pos % 960 == 0) opts.Add((new long[] { 240, 720 }, 0.35)); // short-long snap
                            if (rem >= 1440) opts.Add((new long[] { 240, 240, 720, 240 }, 0.7));    // two eighths into dotted crotchet + eighth
                            if (rem >= 1440) opts.Add((new long[] { 480, 720, 240 }, 0.45));        // crotchet, dotted crotchet, eighth
                            if (rem == MelBar && pos == 0 && !tieIn) opts.Add((new long[] { 720, 720, 480 }, 0.5)); // full-bar tresillo
                            if (rem >= 960) opts.Add((new long[] { -240, 240, 480 }, 0.4));         // off-beat entry into a half note
                        }
                    }

                    // Guaranteed progress: drop any cell that would overrun the bar and always keep a
                    // beat-aligned fallback, so this loop can never spin without advancing pos
                    if (rem < 480)
                    {
                        opts.Clear();
                        opts.Add((new long[] { rem }, 1.0));
                    }
                    opts.RemoveAll(o => o.cell.Sum(Math.Abs) > rem);
                    if (opts.Count == 0) opts.Add((new long[] { Math.Min(rem, 480) }, 1.0));

                    var cell = WeightedPick(opts, rng);
                    if (cell.Length >= 2 && cell.Contains(240)) hasEighths = true;
                    if (cell.Contains(720) || (cell.Length == 3 && cell[1] == 480 && cell[0] == 240) || cell[0] == -240) hasDotted = true;
                    foreach (long d in cell)
                    {
                        if (d > 0) notes.Add((pos, d));
                        pos += Math.Abs(d);
                    }
                }
                if (tieOut) notes.Add((MelBar - MelTpq, MelTpq));

                // Pedagogy: an Eighth-Note drill bar must actually contain beamed quavers,
                // a Dotted/Syncopated bar must contain a dotted or off-beat figure
                bool ok = notes.Count > 0;
                if (tier == 1 && cadence < 2 && !hasEighths) ok = false;
                if (tier == 2 && cadence < 2 && !hasDotted && !tieIn && !tieOut) ok = false;
                if (ok) return notes;
            }
            // Last resort (never observed): plain crotchets that still honour the tie-in/tie-out slots
            var safe = new List<(long t, long d)>();
            long fEnd = tieOut ? MelBar - MelTpq : MelBar;
            for (long t = tieIn ? MelTpq : 0; t < fEnd; t += MelTpq) safe.Add((t, MelTpq));
            if (tieOut) safe.Add((MelBar - MelTpq, MelTpq));
            if (safe.Count == 0) safe.Add((0, MelTpq));
            return safe;
        }

        static MotifSlot[] GenPhraseRhythm(int tier, double density, int cadence, bool allowTies, Random rng)
        {
            bool tie = allowTies && tier >= 2 && rng.NextDouble() < 0.40;
            var b1 = GenBarRhythm(tier, density, 0, tieIn: false, tieOut: tie, rng);
            var b2 = GenBarRhythm(tier, density, Math.Max(1, cadence), tieIn: tie, tieOut: false, rng);
            var slots = new List<MotifSlot>();
            for (int i = 0; i < b1.Count; i++)
            {
                var (t, d) = b1[i];
                bool last = i == b1.Count - 1;
                slots.Add(new MotifSlot(t, (tie && last) ? d + MelTpq : d)); // tied over the barline
            }
            foreach (var (t, d) in b2) slots.Add(new MotifSlot(t + MelBar, d));
            return slots.ToArray();
        }

        static MotifSlot[] GenPairPhraseRhythm(int maxLeap, int cadence, Random rng)
        {
            var slots = new List<MotifSlot>();
            for (int bar = 0; bar < 2; bar++)
            {
                bool cad = bar == 1;
                long o = bar * MelBar;
                var opts = new List<(int id, double w)>
                {
                    (0, maxLeap <= 4 ? 1.3 : 0.45),   // A B A B (crotchets)
                    (1, 1.0),                         // A B(minim) rest
                    (2, cad ? 0.9 : 0.5),             // A(minim) B(minim)
                    (3, cad ? 0.9 : 0.25),            // A B(dotted minim)
                    (4, cad ? 0.1 : 0.35),            // rest A B rest
                };
                switch (WeightedPick(opts, rng))
                {
                    case 0: slots.Add(new(o, 480)); slots.Add(new(o + 480, 480, true)); slots.Add(new(o + 960, 480)); slots.Add(new(o + 1440, 480, true)); break;
                    case 1: slots.Add(new(o, 480)); slots.Add(new(o + 480, 960, true)); break;
                    case 2: slots.Add(new(o, 960)); slots.Add(new(o + 960, 960, true)); break;
                    case 3: slots.Add(new(o, 480)); slots.Add(new(o + 480, 1440, true)); break;
                    default: slots.Add(new(o + 480, 480)); slots.Add(new(o + 960, 480, true)); break;
                }
            }
            return slots.ToArray();
        }

        /// Fit a harvested 2-bar rhythm (16th grid) to what the drill's rhythm tier is allowed to notate.
        static MotifSlot[]? FitHarvestedRhythm(HarvestedMotif hm, int tier)
        {
            int grid = tier == 0 ? 4 : 2; // in 16ths: crotchet grid for tier 0, quaver grid otherwise
            var onsets = new SortedSet<int>();
            foreach (var (s, _) in hm.Slots)
            {
                if (s < 0 || s >= 32) continue;
                int q = (int)Math.Round(s / (double)grid) * grid;
                if (q >= 32) continue;
                onsets.Add(q);
            }
            if (tier == 1)
            {
                // A lone off-beat quaver becomes an on-beat crotchet so the bar reads as clean beamed pairs
                var fixedSet = new SortedSet<int>();
                foreach (int o in onsets)
                    fixedSet.Add(o % 4 == 2 && !onsets.Contains(o - 2) ? o - 2 : o);
                onsets = fixedSet;
            }
            var list = onsets.ToList();
            if (list.Count < 3 || list.Count > 14) return null;

            var slots = new List<MotifSlot>();
            for (int i = 0; i < list.Count; i++)
            {
                int s = list[i];
                int barEnd = s < 16 ? 16 : 32;
                int next = i + 1 < list.Count ? Math.Min(list[i + 1], barEnd) : barEnd;
                int len = next - s;
                if (len <= 0) continue;
                // Long gaps keep a short note followed by a breath, like the reference phrase
                int origLen = hm.Slots.FirstOrDefault(x => Math.Abs(x.Start16 - s) < grid).Len16;
                if (len >= 8 && origLen > 0 && origLen < len / 2) len = Math.Max(4, (origLen + 3) / 4 * 4);
                len = len switch { >= 16 => 16, >= 12 => 12, >= 8 => 8, >= 6 when tier >= 2 => 6, >= 4 => 4, _ => tier >= 1 ? 2 : 4 };
                if (s % 16 + len > 16) len = 16 - s % 16;
                if (tier == 0 && len % 4 != 0) continue;
                if (tier == 1 && len == 2 && !(list.Contains(s + 2) || list.Contains(s - 2))) len = 4;
                if (s % 16 + len > 16) continue;
                slots.Add(new MotifSlot(s * 120L, len * 120L));
            }
            // Remove overlaps, keep inside bars
            var clean = new List<MotifSlot>();
            long cursor = 0;
            foreach (var sl in slots.OrderBy(x => x.TickIn2Bars))
            {
                if (sl.TickIn2Bars < cursor) continue;
                clean.Add(sl);
                cursor = sl.TickIn2Bars + sl.DurTicks;
            }
            if (clean.Count < 3) return null;
            if (clean[^1].DurTicks < 480) clean[^1] = clean[^1] with { DurTicks = Math.Min(480, MelPhrase - clean[^1].TickIn2Bars) };
            return clean.ToArray();
        }

        // =====================================================================
        //  Phrase planning: form, motif development and contour
        // =====================================================================
        enum MotifOp { New, Sequence, Return, Vary, Invert, Fragment, Augment, Diminish }

        class PhrasePlan
        {
            public char Label;
            public MotifOp Op;
            public int RefPhrase = -1;      // Phrase whose melody this one develops
            public int Shift;               // Sequence transposition in scale steps
            public int Cadence;             // 0 none, 1 half, 2 full
            public MotifSlot[] Rhythm = Array.Empty<MotifSlot>();
            public double StartH, PeakH, EndH, PeakPos;
            public int[]? SeedMoves;        // Interval hints from a harvested reference melody
            public bool Breath;             // Shorten the phrase's last note to leave a crotchet rest
        }

        class NotePlan
        {
            public long Tick, Dur;
            public int Bar, Phrase, Section, IdxInPhrase;
            public bool PairSecond, Structural, PhraseFirst, PhraseLast, FinalNote, PoolChanged;
            public bool Penult;             // Note leading into a full cadence (wants re/ti -> do)
            public int Strength;
            public HashSet<int> StartPcs = null!, EndPcs = null!;
            public int ChordRootPc;
            public List<int> Pool = null!;
            public double TargetH;
            public int RefNote = -1;        // Global index of the matching note in the reference phrase
            public bool RefPrevLinked;      // Previous note maps to RefNote-1 (so the interval can be copied)
            public int SeedMove = int.MinValue;
        }

        class MelHyp
        {
            public int[] P = null!;
            public double S;
            public int[] Count = null!;
            public int Repeat, DirRun, LastMove, SkipRun, PrevNct, Steps, Skips;
        }

        // =====================================================================
        //  Composer: plan phrases -> beam-search the pitches -> tidy ties
        // =====================================================================
        static List<MelodyNoteEvent> ComposeCoherentMelody(
            DrillArrangement arr, int bars, int keySig, MelodyConfig cfg, Random rng)
        {
            long totalTicks = (long)bars * MelBar;
            int tonic = ((keySig * 7) % 12 + 12) % 12;
            MelodyStyle style = MelodyStyleFor(arr, rng);
            int tier = Math.Clamp(cfg.RhythmTier, 0, 2);
            bool pairMode = cfg.PairedLeaps is { Length: > 0 };
            int[] allowed = cfg.AllowedSteps is { Length: > 0 } ? cfg.AllowedSteps.Where(s => s > 0).DefaultIfEmpty(1).ToArray() : new[] { 1, 2 };
            int maxStep = allowed.Max();

            // Diatonic ladder: deg[m] = scale steps below m, so moves are measured in lines/spaces like on the stave
            int[] major = { 0, 2, 4, 5, 7, 9, 11 };
            var deg = new int[129];
            for (int m = 1; m <= 128; m++)
                deg[m] = deg[m - 1] + (Array.IndexOf(major, ((m - 1 - tonic) % 12 + 12) % 12) >= 0 ? 1 : 0);

            HashSet<int> PcsAt(long tick)
            {
                tick = Math.Clamp(tick, 0, Math.Max(0, totalTicks - 1));
                return arr.ChordPitchClassesAt((int)(tick / MelBar), (tick % MelBar) / (double)MelTpq);
            }
            ChordStep ChordAtTick(long tick)
            {
                tick = Math.Clamp(tick, 0, Math.Max(0, totalTicks - 1));
                return arr.ChordAt((int)(tick / MelBar), (tick % MelBar) / (double)MelTpq);
            }
            static bool Clash(int midi, HashSet<int> pcs)
            {
                int pc = ((midi % 12) + 12) % 12;
                if (pcs.Contains(pc)) return false;
                foreach (int c in pcs)
                {
                    int d = (pc - c + 12) % 12;
                    if (d is 1 or 11) return true;
                }
                return false;
            }

            // ---------- 1. Form, rhythm and contour for every 2-bar phrase ----------
            int phraseCount = (bars + 1) / 2;
            int sectionCount = (phraseCount + 3) / 4;
            var phrases = new List<PhrasePlan>();

            string gStyle = GrooveStyleId(arr.Groove);
            var harvestPool = pairMode ? new List<HarvestedMotif>()
                : harvestedMelodies.Where(h => h.Style == gStyle).ToList();

            MotifSlot[] NewRhythm(int cadence)
            {
                if (pairMode) return GenPairPhraseRhythm(maxStep, cadence, rng);
                double r = rng.NextDouble();
                if (harvestPool.Count > 0 && r < 0.30)
                {
                    var fit = FitHarvestedRhythm(harvestPool[rng.Next(harvestPool.Count)], tier);
                    if (fit != null) return fit;
                }
                if (r < 0.50 && tier > 0 || r < 0.22)
                {
                    var lib = MotifsFor(style, tier);
                    return lib[rng.Next(lib.Length)];
                }
                return GenPhraseRhythm(tier, cfg.Density, cadence, cfg.AllowBarlineTies, rng);
            }

            static bool SameRhythm(MotifSlot[] a, MotifSlot[] b) =>
                a.Length == b.Length && a.Zip(b).All(z => z.First.TickIn2Bars == z.Second.TickIn2Bars && z.First.DurTicks == z.Second.DurTicks);

            MotifSlot[] VaryBar2(MotifSlot[] src, int cadence)
            {
                // Same opening bar, new answering bar
                var b1 = src.Where(sl => sl.TickIn2Bars < MelBar).ToList();
                if (b1.Count == 0) return src;
                long tieEnd = b1[^1].TickIn2Bars + b1[^1].DurTicks;
                IEnumerable<MotifSlot> b2;
                if (pairMode)
                    b2 = GenPairPhraseRhythm(maxStep, cadence, rng).Where(sl => sl.TickIn2Bars >= MelBar);
                else
                    b2 = GenBarRhythm(tier, cfg.Density, Math.Max(1, cadence), tieIn: tieEnd > MelBar, tieOut: false, rng)
                        .Select(x => new MotifSlot(x.t + MelBar, x.d));
                var res = b1.Concat(b2).ToArray();
                return res.Length >= 2 ? res : src;
            }

            string[][] forms =
            {
                new[] { "a", "a~seq", "b", "a~ret" },   // period with return
                new[] { "a", "b", "a~var", "c" },       // ABAC
                new[] { "a", "a~seq", "b~frag", "c" },  // sentence
                new[] { "a", "b", "a~seq", "b~var" },   // parallel
                new[] { "a", "a~var", "b", "a~inv" },   // mirror answer
                new[] { "a", "a~inv", "b", "a~ret" },
                new[] { "a", "a~aug", "b", "a~ret" },   // augmentation answer
                new[] { "a", "b", "a~dim", "c" },       // diminution development (tier >= 1 only)
            };

            int themePhrase = -1;
            for (int sec = 0; sec < sectionCount; sec++)
            {
                // Diminution halves note values (needs tier >= 1) and would break the paired-leap
                // structure of interval drills, so those forms are only offered when allowed.
                var formPool = forms.Where(f =>
                    (!pairMode || !f.Any(t => t.Contains("~aug") || t.Contains("~dim"))) &&
                    (tier >= 2 || !f.Any(t => t.Contains("~dim")))
                ).ToArray();
                var form = formPool[rng.Next(formPool.Length)];
                var labelFirst = new Dictionary<char, int>();
                bool lastSection = sec == sectionCount - 1;

                // Contour plan: one climax at the top of the range and one dip to the bottom per section
                int nInSec = Math.Min(4, phraseCount - sec * 4);
                int climax = nInSec >= 3 ? (rng.NextDouble() < 0.65 ? 2 : rng.Next(1, nInSec)) : nInSec - 1;
                int low = Enumerable.Range(0, nInSec).Where(k => k != climax).OrderBy(_ => rng.Next()).FirstOrDefault();
                double prevEnd = sec == 0 ? 0.25 + rng.NextDouble() * 0.30 : phrases[^1].EndH;

                for (int k = 0; k < nInSec; k++)
                {
                    int globalIdx = sec * 4 + k;
                    string token = form[k];
                    char label = token[0];
                    string op = token.Contains('~') ? token[(token.IndexOf('~') + 1)..] : "";
                    int cadence = k == nInSec - 1 ? (lastSection || rng.NextDouble() < 0.5 ? 2 : 1)
                                : k == 1 ? 1 : 0;

                    var pp = new PhrasePlan { Label = label, Cadence = cadence };

                    // Later sections develop the theme instead of restating it word for word
                    if (sec > 0 && label == 'a' && op == "") op = rng.NextDouble() < 0.5 ? "var" : "seq";

                    int refIdx = label == 'a' && themePhrase >= 0 ? themePhrase
                               : labelFirst.TryGetValue(label, out int lf) ? lf : -1;

                    if (refIdx < 0 || op == "")
                    {
                        if (op == "frag")
                        {
                            var src = NewRhythm(cadence);
                            var b1 = src.Where(s => s.TickIn2Bars < MelBar && s.TickIn2Bars + s.DurTicks <= MelBar).ToArray();
                            if (b1.Length >= 2)
                            {
                                pp.Rhythm = b1.Concat(b1.Select(s => s with { TickIn2Bars = s.TickIn2Bars + MelBar })).ToArray();
                                pp.Op = MotifOp.Fragment;
                                pp.Shift = rng.NextDouble() < 0.5 ? -1 : 1;
                            }
                            else { pp.Rhythm = src; pp.Op = MotifOp.New; }
                        }
                        else
                        {
                            pp.Op = MotifOp.New;
                            pp.Rhythm = NewRhythm(cadence);
                            // A contrasting phrase should sound different, so avoid copying the theme's rhythm
                            for (int tries = 0; tries < 8 && themePhrase >= 0 && SameRhythm(pp.Rhythm, phrases[themePhrase].Rhythm); tries++)
                                pp.Rhythm = NewRhythm(cadence);
                        }
                        if (!labelFirst.ContainsKey(label)) labelFirst[label] = globalIdx;
                        if (label == 'a' && themePhrase < 0) themePhrase = globalIdx;
                    }
                    else
                    {
                        pp.RefPhrase = refIdx;
                        var refR = phrases[refIdx].Rhythm;
                        switch (op)
                        {
                            case "seq":
                                pp.Op = MotifOp.Sequence; pp.Rhythm = refR;
                                pp.Shift = (rng.NextDouble() < 0.5 ? 1 : 2) * (rng.NextDouble() < 0.6 ? 1 : -1);
                                break;
                            case "inv":
                                pp.Op = MotifOp.Invert; pp.Rhythm = refR;
                                break;
                            case "ret":
                                pp.Op = MotifOp.Return;
                                pp.Rhythm = rng.NextDouble() < 0.5 ? VaryBar2(refR, cadence) : refR;
                                break;
                            case "frag":
                                pp.Op = MotifOp.Fragment;
                                var b1 = refR.Where(s => s.TickIn2Bars < MelBar && s.TickIn2Bars + s.DurTicks <= MelBar).ToArray();
                                pp.Rhythm = b1.Length >= 2 ? b1.Concat(b1.Select(s => s with { TickIn2Bars = s.TickIn2Bars + MelBar })).ToArray() : refR;
                                pp.Shift = rng.NextDouble() < 0.5 ? -1 : 1;
                                break;
                            case "aug":
                                {
                                    pp.Op = MotifOp.Augment;
                                    var augSrc = refR.Where(s => s.TickIn2Bars < MelBar && s.TickIn2Bars + s.DurTicks <= MelBar).ToArray();
                                    bool crossesBar = augSrc.Any(s => s.TickIn2Bars * 2 < MelBar && (s.TickIn2Bars + s.DurTicks) * 2 > MelBar);
                                    pp.Rhythm = augSrc.Length >= 2 && (!crossesBar || cfg.AllowBarlineTies)
                                        ? augSrc.Select(s => new MotifSlot(s.TickIn2Bars * 2, s.DurTicks * 2, s.PairSecond)).ToArray()
                                        : refR;
                                    break;
                                }
                            case "dim":
                                {
                                    pp.Op = MotifOp.Diminish;
                                    var bar0 = refR.Where(s => s.TickIn2Bars < MelBar && s.TickIn2Bars + s.DurTicks <= MelBar).ToArray();
                                    bool allQuarterGrid = bar0.Length >= 2 && bar0.All(s => s.TickIn2Bars % 480 == 0 && s.DurTicks % 480 == 0);
                                    if (allQuarterGrid)
                                    {
                                        // Bar 1: the motif at double speed, stated twice; bar 2: a fresh cadence bar
                                        var half = bar0.Select(s => s with { TickIn2Bars = s.TickIn2Bars / 2, DurTicks = s.DurTicks / 2 }).ToArray();
                                        var cad = GenBarRhythm(tier, cfg.Density, Math.Max(1, cadence), tieIn: false, tieOut: false, rng)
                                            .Select(x => new MotifSlot(x.t + MelBar, x.d));
                                        pp.Rhythm = half.Concat(half.Select(s => s with { TickIn2Bars = s.TickIn2Bars + MelBar / 2 })).Concat(cad).ToArray();
                                    }
                                    else pp.Rhythm = refR;
                                    break;
                                }
                            default:
                                pp.Op = MotifOp.Vary;
                                pp.Rhythm = VaryBar2(refR, cadence);
                                pp.Shift = rng.Next(-1, 2);
                                break;
                        }
                        if (!labelFirst.ContainsKey(label)) labelFirst[label] = globalIdx;
                    }

                    // Harvested contour hint for brand-new phrases
                    if (pp.Op == MotifOp.New && harvestPool.Count > 0 && rng.NextDouble() < 0.5)
                    {
                        var hm = harvestPool[rng.Next(harvestPool.Count)];
                        if (hm.Semis.Length > 0)
                            pp.SeedMoves = hm.Semis.Select(s => Math.Clamp((int)Math.Round(s / 1.75), -maxStep, maxStep)).ToArray();
                    }

                    // Contour control points (0 = bottom of the drill's range, 1 = top)
                    // Shapes vary per phrase: arch, gap-fill (early leap to the peak, then a stepwise
                    // descent), valley (dip and recover) and the rising "question" of a call phrase.
                    // Calls (cadence 0/1) end open and higher; responses (cadence 2) settle low.
                    pp.StartH = prevEnd;
                    pp.PeakPos = 0.35 + rng.NextDouble() * 0.35;
                    if (k == climax)
                    {
                        pp.PeakH = 0.94 + rng.NextDouble() * 0.06;
                        if (rng.NextDouble() < 0.40) pp.PeakPos = 0.12 + rng.NextDouble() * 0.10;   // gap-fill
                    }
                    else if (k == low) pp.PeakH = rng.NextDouble() * 0.06;                           // valley
                    else pp.PeakH = 0.30 + rng.NextDouble() * 0.45;
                    pp.EndH = cadence == 2 ? rng.NextDouble() * 0.35
                            : cadence == 1 ? 0.42 + rng.NextDouble() * 0.30
                            : 0.25 + rng.NextDouble() * 0.5;
                    if (cadence == 0 && k != climax && k != low && rng.NextDouble() < 0.45)
                    {
                        // Rising call: climb through the phrase and stop on an open, higher note
                        pp.PeakPos = 0.82 + rng.NextDouble() * 0.13;
                        pp.PeakH = Math.Min(0.95, Math.Max(pp.PeakH, pp.StartH + 0.2));
                        pp.EndH = Math.Min(0.85, pp.PeakH - 0.05);
                    }
                    // Breathing room after a phrase ending (not for paired-interval drills, never the last phrase)
                    pp.Breath = !pairMode && globalIdx < phraseCount - 1 && rng.NextDouble() < (cadence >= 1 ? 0.65 : 0.35);
                    prevEnd = pp.EndH;
                    phrases.Add(pp);
                }
            }

#if DEV_TOOLS
            if (Environment.GetEnvironmentVariable("ZIMRA_MELDEBUG") == "1")
                Console.WriteLine("    form: " + string.Join(" ", phrases.Select(q => $"{q.Label}:{q.Op}{(q.Shift != 0 ? q.Shift.ToString("+0;-0") : "")}@{q.RefPhrase}")));
#endif
            // ---------- 2. Expand phrases into a flat note plan ----------
            var plan = new List<NotePlan>();
            var phraseStartNote = new List<int>();
            List<int>? lastPool = null;
            for (int ph = 0; ph < phrases.Count; ph++)
            {
                var pp = phrases[ph];
                phraseStartNote.Add(plan.Count);
                int section = ph / 4;
                var slots = pp.Rhythm;
                for (int h = 0; h < slots.Length; h++)
                {
                    long tick = (long)ph * MelPhrase + slots[h].TickIn2Bars;
                    if (tick >= totalTicks) break;
                    long dur = Math.Min(slots[h].DurTicks, totalTicks - tick);
                    if (pp.Breath && h == slots.Length - 1 && tick % MelTpq == 0 && dur >= MelTpq * 2
                        && tick + dur == (long)(ph + 1) * MelPhrase)
                        dur -= MelTpq;                               // crotchet rest before the next phrase
                    if (dur < 120) continue;
                    int bar = (int)(tick / MelBar);
                    var pool = cfg.PoolForBar(bar);
                    if (pool.Count == 0) continue;

                    var np = new NotePlan
                    {
                        Tick = tick, Dur = dur, Bar = bar, Phrase = ph, Section = section, IdxInPhrase = h,
                        PairSecond = slots[h].PairSecond, Pool = pool,
                        StartPcs = PcsAt(tick), EndPcs = PcsAt(tick + dur - 1),
                    };
                    var ch = ChordAtTick(tick);
                    np.ChordRootPc = ((tonic + ch.SemitoneOffset) % 12 + 12) % 12;
                    np.Strength = tick % (MelTpq * 2) == 0 ? 2
                                : (tick > 0 && !np.StartPcs.SetEquals(PcsAt(tick - 1))) ? 2
                                : tick % MelTpq == 0 ? 1 : 0;
                    np.Structural = np.Strength == 2 || dur >= MelTpq * 2;
                    np.PoolChanged = lastPool != null && !ReferenceEquals(pool, lastPool) && !pool.SequenceEqual(lastPool);
                    lastPool = pool;

                    double t = slots[h].TickIn2Bars / (double)MelPhrase;
                    np.TargetH = t <= pp.PeakPos
                        ? pp.StartH + (pp.PeakH - pp.StartH) * (t / pp.PeakPos)
                        : pp.PeakH + (pp.EndH - pp.PeakH) * ((t - pp.PeakPos) / Math.Max(0.05, 1 - pp.PeakPos));
                    if (pp.SeedMoves != null && h > 0 && h - 1 < pp.SeedMoves.Length) np.SeedMove = pp.SeedMoves[h - 1];
                    plan.Add(np);
                }
                if (plan.Count > phraseStartNote[^1])
                {
                    plan[phraseStartNote[^1]].PhraseFirst = true;
                    var last = plan[^1];
                    last.PhraseLast = true;
                    last.Structural = true;
                    if (pp.Cadence == 2 && plan.Count - 2 >= phraseStartNote[^1]) plan[^2].Penult = true;
                }
            }
            if (plan.Count == 0) return new List<MelodyNoteEvent>();
            plan[^1].FinalNote = true;

            // Link every developed phrase's notes to the matching notes of its reference phrase
            for (int ph = 0; ph < phrases.Count; ph++)
            {
                var pp = phrases[ph];
                int s0 = phraseStartNote[ph];
                int s1 = ph + 1 < phrases.Count ? phraseStartNote[ph + 1] : plan.Count;
                bool internalFrag = pp.Op == MotifOp.Fragment && pp.RefPhrase < 0;
                int refPh = internalFrag ? ph : pp.RefPhrase;
                if (refPh < 0) continue;
                int r0 = phraseStartNote[refPh];
                int r1 = refPh + 1 < phrases.Count ? phraseStartNote[refPh + 1] : plan.Count;

                for (int n = s0; n < s1; n++)
                {
                    long local = plan[n].Tick - (long)ph * MelPhrase;
                    if (pp.Op == MotifOp.Fragment)
                    {
                        if (local < MelBar && !internalFrag) { } // bar 1 of a fragment echoes bar 1 of the reference
                        else if (local >= MelBar) local -= MelBar;
                        else continue;
                    }
                    // Augmented/diminished phrases keep the reference's interval shape: map their
                    // stretched/compressed ticks back onto the reference grid before matching.
                    if (pp.Op == MotifOp.Augment) local /= 2;
                    else if (pp.Op == MotifOp.Diminish)
                    {
                        if (local >= MelBar) continue;              // the cadence bar is new material
                        local = (local % (MelBar / 2)) * 2;
                    }
                    for (int r = r0; r < r1; r++)
                    {
                        if (r >= n) break;
                        if (plan[r].Tick - (long)refPh * MelPhrase == local) { plan[n].RefNote = r; break; }
                    }
                }
                for (int n = s0 + 1; n < s1; n++)
                    plan[n].RefPrevLinked = plan[n].RefNote > 0 && plan[n - 1].RefNote == plan[n].RefNote - 1;
            }

            // ---------- 3. Beam search over pitches ----------
            var anchors = cfg.AnchorPitches;
            const int Beam = 40;
            double noise = 0.75;
            int N = plan.Count;

            double Eval(MelHyp hy, int n, int p, bool relaxed)
            {
                var np = plan[n];
                int prevP = n > 0 ? hy.P[n - 1] : -1;
                bool first = n == 0 || np.PoolChanged;
                int pc = p % 12;
                bool isCt = np.StartPcs.Contains(pc);
                bool endCt = np.EndPcs.Contains(pc);
                bool clash = Clash(p, np.StartPcs) || Clash(p, np.EndPcs);
                bool tension = !isCt && !clash;
                int relChord = (pc - np.ChordRootPc + 12) % 12;
                int sDeg = (pc - tonic + 12) % 12;
                double s = rng.NextDouble() * noise;
                double reject = relaxed ? -30 : double.NegativeInfinity;

                // --- Harmony: chord tones on strong beats, colour and passing notes in between ---
                if (np.Structural)
                {
                    if (isCt) s += 4.0;
                    else if (clash) s -= 25;
                    else s += np.PhraseLast ? -4.0 : style == MelodyStyle.Classical ? -2.4 : -0.7;
                    if (np.Dur >= MelTpq * 2 && !endCt) s -= clash ? 10 : 3.0;
                }
                else if (np.Strength == 1)
                    s += isCt ? 1.0 : tension ? 0.9 : -16;
                else
                    s += isCt ? 0.6 : tension ? 0.8 : (np.Dur >= MelTpq ? -16 : -1.2);

                int m = first ? 0 : deg[p] - deg[prevP];
                int am = Math.Abs(m);

                if (!first)
                {
                    // Non-chord notes are approached and left by step (passing / neighbour / colour notes)
                    if (!isCt && am != 1) s -= clash ? 6 : 1.2;
                    if (hy.PrevNct == 2 && am != 1) s -= 8;
                    else if (hy.PrevNct == 1 && am != 1) s -= 1.2;
                    if (hy.PrevNct > 0 && !isCt && am == 1) s -= 0.6;
                    if (hy.PrevNct > 0 && am == 1 && isCt) s += 0.8;
                    if (hy.PrevNct > 0 && am == 1 && isCt && np.Strength == 2) s += 0.6;   // tension released onto a strong beat

                    // --- Melodic motion ---
                    if (pairMode)
                    {
                        if (np.PairSecond)
                        {
                            if (!cfg.PairedLeaps!.Contains(am)) return reject;
                            s += 2.0;
                        }
                        else
                        {
                            s += am switch { 0 => -1.5, 1 => 2.0, 2 => 1.6, 3 => 0.2, _ => -2.5 - am };
                            if (hy.LastMove != 0 && m != 0 && Math.Sign(m) == -Math.Sign(hy.LastMove)) s += 2.0; // fill the gap
                            else if (m != 0 && Math.Sign(m) == Math.Sign(hy.LastMove)) s -= 1.2;
                        }
                    }
                    else
                    {
                        bool ok = am == 0 ? (cfg.AllowRepeats || !cfg.StrictSteps)
                                : cfg.StrictSteps ? allowed.Contains(am) : am <= maxStep;
                        if (!ok) return reject;

                        if (am == 0)
                        {
                            bool hooky = cfg.AllowRepeats || style == MelodyStyle.Edm;
                            s += hooky ? (hy.Repeat < 1 ? 0.3 : hy.Repeat < 2 ? -1.0 : -6) : (hy.Repeat < 1 ? -1.8 : -6);
                        }
                        else if (cfg.StrictSteps)
                        {
                            s += 1.6;
                            if (am >= 2 && hy.Skips < hy.Steps) s += 1.0;      // keep steps and skips balanced
                            if (am == 1 && hy.Steps < hy.Skips) s += 1.0;
                        }
                        else s += am switch { 1 => 2.4, 2 => 1.5, 3 => 0.3, _ => -0.5 * (am - 3) };

                        if (Math.Abs(hy.LastMove) >= 3 && m == 0) s -= 1.0;   // a leap wants recovering, not stalling
                        if (Math.Abs(hy.LastMove) >= 3 && m != 0)
                        {
                            if (Math.Sign(m) == -Math.Sign(hy.LastMove) && am <= 2) s += 2.2;
                            else if (Math.Sign(m) == Math.Sign(hy.LastMove) && am >= 2) s -= 2.5;
                        }
                        if (m != 0 && Math.Sign(m) == Math.Sign(hy.LastMove) && hy.DirRun >= 4) s -= 1.8;
                        if (am >= 2 && hy.SkipRun >= 2) s -= 1.4;          // don't just arpeggiate the chord
                    }
                    if (Math.Abs(p - prevP) == 6) s -= 3.0;                // no melodic tritones

                    // --- Motif development ---
                    if (np.RefNote >= 0 && np.RefPrevLinked)
                    {
                        int refMove = deg[hy.P[np.RefNote]] - deg[hy.P[np.RefNote - 1]];
                        var op = phrases[np.Phrase].Op;
                        int want = op == MotifOp.Invert ? -refMove : refMove;
                        if (m == want) s += 3.0;
                        else if (want != 0 && Math.Sign(m) == Math.Sign(want)) s += 1.0;
                        else if (want != 0 && m != 0) s -= 0.8;
                    }
                    else if (np.SeedMove != int.MinValue)
                    {
                        if (m == np.SeedMove) s += 1.6;
                        else if (np.SeedMove != 0 && Math.Sign(m) == Math.Sign(np.SeedMove)) s += 0.6;
                    }
                }
                else if (n > 0 && np.PoolChanged)
                {
                    // Zone change (ledger drill): enter the new zone near its edge closest to where we were
                    s -= Math.Abs(p - prevP) * 0.05;
                }

                if (np.RefNote >= 0 && !np.RefPrevLinked)
                {
                    var pp = phrases[np.Phrase];
                    int refPoolLo = deg[plan[np.RefNote].Pool[0]];
                    int tgt = deg[np.Pool[0]] + (deg[hy.P[np.RefNote]] - refPoolLo) + pp.Shift;
                    s -= 1.4 * Math.Abs(deg[p] - tgt);
                }

                // --- Contour and range coverage ---
                int lo = deg[np.Pool[0]], hi = deg[np.Pool[^1]];
                double span = Math.Max(1, hi - lo);
                double target = lo + np.TargetH * span;
                s -= (pairMode ? 1.2 : 1.7) * Math.Abs(deg[p] - target) / span * 4.0;

                int cnt = hy.Count[p];
                if (cnt == 0) s += cfg.CoverageWeight * 1.4 * (p == np.Pool[0] || p == np.Pool[^1] ? 1.6 : 1.0);
                else s -= 0.28 * Math.Max(0, cnt - 1);

                // --- Drill focus pitches ---
                if (anchors != null)
                {
                    bool anchored = anchors.Contains(p);
                    if (np.Structural || np.PhraseFirst) s += anchored ? cfg.AnchorWeight : -cfg.AnchorWeight * 0.35;
                    else if (np.Strength == 1 && anchored) s += cfg.AnchorWeight * 0.3;
                    if (anchored)
                    {
                        int minCnt = int.MaxValue;
                        foreach (int a in anchors) if (a >= np.Pool[0] && a <= np.Pool[^1]) minCnt = Math.Min(minCnt, hy.Count[a]);
                        if (cnt == minCnt) s += 1.2;   // rotate through every landmark
                    }
                }

                // --- Cadences ---
                if (np.PhraseLast)
                {
                    int cad = phrases[np.Phrase].Cadence;
                    if (cad == 1) s += sDeg is 2 or 7 or 11 && isCt ? 3.0 : sDeg == 0 ? -2.0 : 0;
                    else if (cad == 2)
                    {
                        s += sDeg == 0 ? (isCt ? 6.0 : 1.0) : (sDeg is 3 or 4 && isCt ? 2.0 : -1.5);
                        if (!first) s += am == 1 ? 1.0 : am >= 3 ? -1.0 : 0;
                    }
                    else if (cad == 0 && !pairMode)
                        s += sDeg == 0 ? -0.8 : isCt && sDeg is 2 or 4 or 7 or 11 ? 1.0 : 0;   // a call ends open
                    if (np.FinalNote && sDeg == 0 && isCt) s += 4.0;
                }
                else if (np.Penult && !clash && sDeg is 2 or 11) s += 1.4;   // re / ti leading into the cadence
                if (n == 0 && isCt) s += 2.0;

                // --- Style colour ---
                if (style == MelodyStyle.Edm)
                {
                    bool penta = sDeg is 0 or 2 or 4 or 7 or 9;
                    s += penta ? 0.6 : (np.Strength >= 1 && !isCt ? -0.6 : 0);
                }
                else if (style == MelodyStyle.Jazz)
                {
                    if (relChord is 3 or 4 or 10 or 11 && np.Strength >= 1) s += 1.0;
                    if (relChord is 2 or 9 && !np.PhraseLast && tension) s += 0.6;
                }
                else if (np.Tick % MelBar == 0 && relChord is 0 or 3 or 4 or 7) s += 0.4;

                return s;
            }

            var beam = new List<MelHyp> { new MelHyp { P = new int[N], Count = new int[128] } };
            for (int n = 0; n < N; n++)
            {
                var np = plan[n];
                var children = new List<(int parent, int p, double s)>();
                for (int pass = 0; pass < 2 && children.Count == 0; pass++)
                {
                    bool relaxed = pass == 1;
                    for (int bi = 0; bi < beam.Count; bi++)
                        foreach (int p in np.Pool)
                        {
                            double sc = Eval(beam[bi], n, p, relaxed);
                            if (!double.IsNegativeInfinity(sc)) children.Add((bi, p, beam[bi].S + sc));
                        }
                }
                children.Sort((a, b) => b.s.CompareTo(a.s));

                var next = new List<MelHyp>(Beam);
                var seen = new HashSet<(int, int, int)>();
                foreach (var (parent, p, sc) in children)
                {
                    var ph = beam[parent];
                    int prev1 = n > 0 ? ph.P[n - 1] : -1;
                    if (!seen.Add((p, prev1, ph.Repeat))) continue; // keep the beam diverse
                    bool newSection = n > 0 && plan[n - 1].Section != np.Section;
                    int prevP = n > 0 ? ph.P[n - 1] : p;
                    int m = (n == 0 || np.PoolChanged) ? 0 : deg[p] - deg[prevP];
                    int am = Math.Abs(m);
                    bool isCt = np.StartPcs.Contains(p % 12);
                    bool clash = Clash(p, np.StartPcs) || Clash(p, np.EndPcs);
                    var hyp = new MelHyp
                    {
                        P = (int[])ph.P.Clone(),
                        S = sc,
                        Count = newSection ? new int[128] : (int[])ph.Count.Clone(),
                        Repeat = (n > 0 && m == 0 && !np.PoolChanged) ? ph.Repeat + 1 : 0,
                        DirRun = m != 0 && Math.Sign(m) == Math.Sign(ph.LastMove) ? ph.DirRun + 1 : (m != 0 ? 1 : 0),
                        LastMove = m,
                        SkipRun = am >= 2 ? ph.SkipRun + 1 : 0,
                        PrevNct = isCt ? 0 : clash ? 2 : 1,
                        Steps = ph.Steps + (am == 1 ? 1 : 0),
                        Skips = ph.Skips + (am >= 2 ? 1 : 0),
                    };
                    hyp.P[n] = p;
                    hyp.Count[p]++;
                    next.Add(hyp);
                    if (next.Count >= Beam) break;
                }
                if (next.Count == 0) break;
                beam = next;
            }

            // Pick one of the best few lines so that reloading the same drill feels fresh
            double roll = rng.NextDouble();
            int pickIdx = beam.Count >= 3 && roll > 0.80 ? 2 : beam.Count >= 2 && roll > 0.55 ? 1 : 0;
            var best = beam[pickIdx];

            // ---------- 4. Emit, dropping barline ties that would rub against the next chord ----------
            var result = new List<MelodyNoteEvent>(N);
            for (int n = 0; n < N; n++)
            {
                var np = plan[n];
                long dur = np.Dur;
                long barEnd = (np.Tick / MelBar + 1) * MelBar;
                if (np.Tick + dur > barEnd && (Clash(best.P[n], np.EndPcs) || !cfg.AllowBarlineTies))
                    dur = barEnd - np.Tick;
                result.Add(new MelodyNoteEvent(np.Tick, dur, best.P[n]));
            }
            return result;
        }
    }
}
