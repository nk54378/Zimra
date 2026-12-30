using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace RhythmGameUI
{
    /// <summary>Everything derived from the .mid file: notes, rests, barlines, chord zones and timing helpers.</summary>
    class Chart
    {
        public TempoMap Tempo = TempoMap.Default;
        public bool HasMidi;
        public List<MusicSymbol> Symbols = new();
        public List<float> Barlines = new();
        public List<float> BeatTimes = new();
        public List<CompingZone> Zones = new();
        public List<BeamGroup> Beams = new();
        public List<TupletGroup> Tuplets = new();
        public bool DetectTriplets = true;  // from the level's "Triplets" setting
        public int TimeSigNum = 4, TimeSigDen = 4;
        public int KeySignature;            // +sharps / -flats
        public bool IsMinor;                // true when the chart sits in the relative minor of KeySignature
        public int MidiKeySignature;
        public bool MidiIsMinor;
        public List<(float TimeSeconds, int KeySig, bool IsMinor)> MidiKeyChanges = new();
        public List<(float TimeSeconds, int KeySig, bool IsMinor)> KeyChanges = new();

        public (int keySig, bool isMinor) KeyAt(float t)
        {
            int ks = KeySignature;
            bool min = IsMinor;
            foreach (var kc in KeyChanges)
            {
                if (kc.TimeSeconds > t + 0.01f) break;
                ks = kc.KeySig;
                min = kc.IsMinor;
            }
            return (ks, min);
        }

        public int MaxKeySigCount =>
            Math.Max(Math.Abs(KeySignature), KeyChanges.Count > 0 ? KeyChanges.Max(k => Math.Abs(k.KeySig)) : 0);
        public float LeadIn;                // seconds of count-in before bar 1
        public float LastMusicTime;
        public int PlayableCount;
        public List<FreestyleSection> Freestyles = new();

        // ---------------- Time conversion ----------------
        public float TicksToSeconds(long ticks) =>
            (float)(TimeConverter.ConvertTo<MetricTimeSpan>(Math.Max(0, ticks), Tempo).TotalMicroseconds / 1_000_000.0);

        public long SecondsToTicks(float seconds) =>
            TimeConverter.ConvertFrom(new MetricTimeSpan((long)(Math.Max(0f, seconds) * 1_000_000L)), Tempo);

        /// <summary>Bar and beat are 1-based, exactly as written in the JSON.</summary>
        public float BarBeatToSeconds(int bar, double beat) =>
            TicksToSeconds(BarBeatToTicks(bar, beat));

        public long BarBeatToTicks(int bar, double beat) =>
            TimeConverter.ConvertFrom(new BarBeatFractionTimeSpan(Math.Max(0, bar - 1), Math.Max(0.0, beat - 1.0)), Tempo);

        public (int bar, double beat) SecondsToBarBeat(float seconds)
        {
            var bb = TimeConverter.ConvertTo<BarBeatFractionTimeSpan>(SecondsToTicks(seconds), Tempo);
            return ((int)bb.Bars + 1, bb.Beats + 1.0);
        }

        public float BeatsAfter(float startSeconds, double beats)
        {
            if (beats <= 0) return 0f;
            long start = SecondsToTicks(startSeconds);
            long len = TimeConverter.ConvertFrom(new MusicalTimeSpan((long)Math.Round(beats * 1000), TimeSigDen * 1000L), Tempo);
            return TicksToSeconds(start + len) - TicksToSeconds(start);
        }

        /// <summary>
        /// Length in seconds of the beat starting at <paramref name="atSeconds"/>. Gameplay calls this many times per
        /// frame (scroll speed, barline spacing, rubato), so it reads the precomputed beat grid with a binary search
        /// instead of going through DryWetMidi's tempo-map conversion, which allocates and was a major source of frame
        /// drops. Falls back to the exact conversion only before the grid has been built.
        /// </summary>
        public float SecondsPerBeat(float atSeconds)
        {
            atSeconds = Math.Max(0f, atSeconds);
            if (BeatTimes.Count < 2) return BeatsAfter(atSeconds, 1.0);
            double spb = TimeAtBeat(BeatPosition(atSeconds) + 1.0) - atSeconds;
            return spb > 1e-4 ? (float)spb : BeatsAfter(atSeconds, 1.0);
        }

        /// <summary>Inverse of <see cref="BeatPosition"/>: the time (seconds) of a continuous beat position.</summary>
        public double TimeAtBeat(double beat)
        {
            if (BeatTimes.Count < 2) return beat * 0.5;
            if (beat < 0) return BeatTimes[0] + beat * (BeatTimes[1] - BeatTimes[0]);
            int i = (int)Math.Floor(beat);
            if (i >= BeatTimes.Count - 1)
                return BeatTimes[^1] + (beat - (BeatTimes.Count - 1)) * (BeatTimes[^1] - BeatTimes[^2]);
            return BeatTimes[i] + (beat - i) * (BeatTimes[i + 1] - BeatTimes[i]);
        }

        /// <summary>Continuous beat position (0 at bar 1 beat 1, negative during the count-in).</summary>
        public double BeatPosition(float t)
        {
            if (BeatTimes.Count < 2) return t / 0.5;
            if (t < BeatTimes[0]) return (t - BeatTimes[0]) / (BeatTimes[1] - BeatTimes[0]);
            int i = BeatTimes.BinarySearch(t);
            if (i < 0) i = ~i - 1;
            if (i >= BeatTimes.Count - 1)
            {
                float last = BeatTimes[^1] - BeatTimes[^2];
                return BeatTimes.Count - 1 + (t - BeatTimes[^1]) / last;
            }
            return i + (t - BeatTimes[i]) / (BeatTimes[i + 1] - BeatTimes[i]);
        }

        public void ResetRuntimeState()
        {
            foreach (var s in Symbols)
            {
                s.IsHit = s.IsMissed = s.Skipped = s.EnemyResolved = false;
                s.CustomColor = null;
            }
            foreach (var z in Zones)
            {
                z.AccumulatedHoldTime = 0f;
                z.HasStruck = z.MissedInitialStrike = z.IsScored = z.EnemyResolved = z.IsBeingHeld = false;
                z.InitialStrikeDiff = 999f;
                z.StrikeFlashTimer = 0f;
            }
            foreach (var f in Freestyles)
            {
                f.EarnedPoints = 0;
                f.Completed = false;
                f.RunCooldownTimer = 0f;
                f.PitchCooldowns.Clear();
            }
        }
    }

    /// <summary>Everything derived from the .json file.</summary>
    class LevelData
    {
        public LevelConfig Config = new();
        public List<GameEvent> Events = new();
        public List<Decoration> Decorations = new();
        public List<string> Warnings = new();
        public float LastEventTime;
    }

    static class StaffMath
    {
        static readonly int[] NaturalPc    = { 0, 2, 4, 5, 7, 9, 11 }; // C D E F G A B
        public static readonly int[] SharpOrder = { 3, 0, 4, 1, 5, 2, 6 };  // F C G D A E B (key-signature order)
        public static readonly int[] FlatOrder  = { 6, 2, 5, 1, 4, 0, 3 };  // B E A D G C F

        static readonly int[] SharpLetters = { 0, 0, 1, 1, 2, 3, 3, 4, 4, 5, 5, 6 };
        static readonly int[] SharpAccs    = { 0, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 0 };
        static readonly int[] FlatLetters  = { 0, 1, 1, 2, 2, 3, 4, 4, 5, 5, 6, 6 };
        static readonly int[] FlatAccs     = { 0, -1, 0, -1, 0, 0, -1, 0, -1, 0, -1, 0 };
        static readonly int[] MixedLetters = { 0, 0, 1, 2, 2, 3, 3, 4, 4, 5, 6, 6 };
        static readonly int[] MixedAccs    = { 0, 1, 0, -1, 0, 0, 1, 0, 1, 0, -1, 0 };

        // Krumhansl-Schmuckler tonal profiles (L2-normalized) for major vs. relative minor detection
        static readonly double[] KsMajor = { 0.483, 0.170, 0.265, 0.177, 0.333, 0.311, 0.192, 0.395, 0.182, 0.278, 0.174, 0.219 };
        static readonly double[] KsMinor = { 0.461, 0.195, 0.256, 0.392, 0.189, 0.257, 0.185, 0.346, 0.290, 0.196, 0.243, 0.231 };

        // Treble staff steps for key signature accidentals (bass = +2)
        public static readonly int[] SharpSigSteps = { 0, 3, -1, 2, 5, 1, 4 };
        public static readonly int[] FlatSigSteps  = { 4, 1, 5, 2, 6, 3, 7 };

        public static int[] KeySigAccs(int keySig)
        {
            var accs = new int[7];
            if (keySig > 0) for (int i = 0; i < Math.Min(7, keySig); i++) accs[SharpOrder[i]] = 1;
            else if (keySig < 0) for (int i = 0; i < Math.Min(7, -keySig); i++) accs[FlatOrder[i]] = -1;
            return accs;
        }

        /// <summary>Single-note fallback spelling (used for live held keys or when no sequence context exists).</summary>
        public static (int letter, int accidental) Spell(int pitch, int keySig, bool isMinor = false)
        {
            int pc = ((pitch % 12) + 12) % 12;
            var keyAccs = KeySigAccs(keySig);
            var cands = CandidatesFor(pc, keyAccs);
            if (cands.Length == 1) return cands[0];

            int majorTonic = ((keySig * 7) % 12 + 12) % 12;
            int modeTonic = isMinor ? (majorTonic + 9) % 12 : majorTonic;
            int rel = (pc - modeTonic + 12) % 12;
            double bias = ModeSharpBias(rel, isMinor, keySig);

            return cands
                .OrderByDescending(c => (c.acc >= 0 ? bias : -bias) - EnharmonicWhitePenalty(c.letter, c.acc, keyAccs))
                .First();
        }

        public static (int treble, int bass) StepsFromSpelling(int pitch, int letter, int accidental)
        {
            // Subtracting accidental keeps octave boundaries exact for B#3 (60 -> 59 -> oct 3) and Cb4 (59 -> 60 -> oct 4)
            int octave = (pitch - accidental) / 12 - 1;
            int absolute = octave * 7 + letter;
            return (38 - absolute, 26 - absolute);
        }

        /// <summary>Staff steps from the top line: treble top line = F5 = 0, bass top line = A3 = 0.</summary>
        public static (int treble, int bass) Steps(int pitch, int keySig, bool isMinor = false)
        {
            var (letter, acc) = Spell(pitch, keySig, isMinor);
            return StepsFromSpelling(pitch, letter, acc);
        }

        /// <summary>Distinguishes the key signature's Major key from its Relative Minor (even when DAWs export Scale=0).</summary>
        public static bool DetectMinor(List<Note> notes, int keySig, byte? midiScale)
        {
            if (notes.Count == 0) return midiScale == 1;

            int majorTonic = ((keySig * 7) % 12 + 12) % 12;
            int minorTonic = (majorTonic + 9) % 12;

            var hist = new double[12];
            foreach (var n in notes)
                hist[n.NoteNumber % 12] += Math.Max(1L, n.Length);

            double norm = Math.Sqrt(hist.Sum(v => v * v));
            if (norm < 1e-6) return midiScale == 1;
            for (int i = 0; i < 12; i++) hist[i] /= norm;

            double majScore = 0, minScore = 0;
            for (int i = 0; i < 12; i++)
            {
                majScore += hist[(majorTonic + i) % 12] * KsMajor[i];
                minScore += hist[(minorTonic + i) % 12] * KsMinor[i];
            }

            // Harmonic-minor raised 7th (e.g. C# in D minor) is a strong indicator of the relative minor
            int leadingTonePc = (minorTonic + 11) % 12;
            if (hist[leadingTonePc] > 0.04) minScore += 0.07;
            if (midiScale == 1) minScore += 0.09;

            // Cadential check: lowest note of the final chord often sits on the true tonic
            var lastNote = notes[^1];
            int finalRoot = notes.Where(n => Math.Abs(n.Time - lastNote.Time) <= 120).Min(n => n.NoteNumber) % 12;
            if (finalRoot == minorTonic) minScore += 0.05;
            else if (finalRoot == majorTonic) majScore += 0.05;

            return minScore > majScore;
        }

        static (int letter, int acc)[] CandidatesFor(int pc, int[] keyAccs)
        {
            // 1. Diatonic to the key signature -> single unambiguous spelling
            for (int l = 0; l < 7; l++)
                if ((NaturalPc[l] + keyAccs[l] + 12) % 12 == pc)
                    return new[] { (l, keyAccs[l]) };

            // 2. Non-diatonic -> all valid single-accidental spellings {-1, 0, +1}
            var list = new List<(int letter, int acc)>(2);
            for (int l = 0; l < 7; l++)
            {
                for (int acc = -1; acc <= 1; acc++)
                {
                    if ((NaturalPc[l] + acc + 12) % 12 == pc)
                        list.Add((l, acc));
                }
            }
            if (list.Count == 0) list.Add((MixedLetters[pc], MixedAccs[pc]));
            return list.ToArray();
        }

        static double EnharmonicWhitePenalty(int letter, int acc, int[] keyAccs)
        {
            // Avoid E#, B#, Fb, Cb unless their natural-letter neighbour is already altered in the key sig
            bool isWhiteEnharmonic = (letter == 2 && acc == 1) || (letter == 6 && acc == 1)
                                  || (letter == 3 && acc == -1) || (letter == 0 && acc == -1);
            if (!isWhiteEnharmonic) return 0.0;
            int adjLetter = acc > 0 ? (letter + 1) % 7 : (letter + 6) % 7;
            return keyAccs[adjLetter] == acc ? 1.8 : 6.0;
        }

        /// <summary>Positive = prefer sharp/raised letter, negative = prefer flat/lowered letter.</summary>
        static double ModeSharpBias(int relSemis, bool isMinor, int keySig)
        {
            double keyTieBreak = keySig > 0 ? 0.35 : keySig < 0 ? -0.35 : 0.0;
            if (isMinor)
            {
                return relSemis switch
                {
                    11 =>  3.5, // Raised 7th (leading tone: C# in Dm, F# in Gm, G# in Am)
                    9  =>  2.2, // Raised 6th (melodic minor: B-nat in Dm, F# in Am)
                    4  =>  2.0, // Major 3rd / Picardy / V/iv (F# in Dm)
                    6  =>  0.6, // #4 (G# in Dm)
                    1  => -3.0, // b2 Neapolitan / Phrygian (Eb in Dm)
                    _  => keyTieBreak
                };
            }
            return relSemis switch
            {
                6  =>  2.2, // #4 / V/V (B-nat in F, F# in C)
                1  =>  1.0, // #1 / V/ii (F# in F, C# in C)
                8  => -0.4, // #5 vs b6 (context easily overrides)
                3  => -2.2, // b3 modal mixture (Ab in F, Eb in C)
                10 => -2.5, // b7 Mixolydian / V/IV (Eb in F, Bb in C)
                _  => keyTieBreak
            };
        }

        /// <summary>
        /// Contextually spells every note in the MIDI using:
        ///   (1) major/minor tonal function, (2) melodic semitone resolution & neighbour clash avoidance,
        ///   (3) simultaneous stacked-third chord spelling, and (4) same-bar accidental economy.
        /// </summary>
        public static (int letter, int acc)[] SpellNotes(List<Note> notes, Chart chart, Func<Note, bool> isBass)
        {
            int n = notes.Count;
            var result = new (int letter, int acc)[n];
            if (n == 0) return result;

            int keySig = chart.KeySignature;
            bool isMinor = chart.IsMinor;
            var keyAccs = KeySigAccs(keySig);
            int majorTonic = ((keySig * 7) % 12 + 12) % 12;
            int modeTonic = isMinor ? (majorTonic + 9) % 12 : majorTonic;

            var times = new float[n];
            var staffs = new int[n];
            var bars = new int[n];
            var isZone = new bool[n];
            var cands = new (int letter, int acc)[n][];
            var fixedMask = new bool[n];

            int BarOf(float t)
            {
                int idx = chart.Barlines.BinarySearch(t + 0.01f);
                return idx >= 0 ? idx : Math.Max(0, ~idx - 1);
            }

            // Initialize diatonic notes to their fixed key-signature spelling and chromatic notes to their tonal default
            for (int i = 0; i < n; i++)
            {
                var note = notes[i];
                times[i] = chart.TicksToSeconds(note.Time);
                staffs[i] = isBass(note) ? 1 : 0;
                bars[i] = BarOf(times[i]);
                isZone[i] = (int)note.Channel is 1 or 2;
                int pc = note.NoteNumber % 12;
                cands[i] = CandidatesFor(pc, keyAccs);
                fixedMask[i] = cands[i].Length == 1;
                result[i] = fixedMask[i] ? cands[i][0] : Spell(note.NoteNumber, keySig, isMinor);
            }

            // Two passes: pass 0 resolves chromatic notes against diatonic neighbours/chords;
            // pass 1 refines fully-chromatic chords (e.g. F#-A#-C#) and multi-note chromatic runs.
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < n; i++)
                {
                    if (fixedMask[i]) continue;

                    int pitch = notes[i].NoteNumber;
                    int pc = pitch % 12;
                    int rel = (pc - modeTonic + 12) % 12;
                    float ti = times[i];
                    int st = staffs[i];
                    int bar = bars[i];
                    bool zone = isZone[i];
                    float chordTol = zone ? 0.10f : 0.025f;

                    // Collect simultaneous chord notes, plus immediate incoming/outgoing melodic neighbours on the same stave
                    var chordIndices = new List<int>();
                    var prevIndices = new List<int>();
                    var nextIndices = new List<int>();
                    var barIndices = new List<int>();

                    float prevTime = float.NegativeInfinity;
                    for (int j = i - 1; j >= 0; j--)
                    {
                        if (ti - times[j] > 2.5f && bars[j] < bar) break;
                        if (bars[j] == bar && staffs[j] == st && isZone[j] == zone) barIndices.Add(j);

                        float dt = ti - times[j];
                        if (dt <= chordTol && isZone[j] == zone && (!zone || staffs[j] == st))
                            chordIndices.Add(j);
                        else if (staffs[j] == st && isZone[j] == zone && dt > chordTol && dt <= 2.0f)
                        {
                            if (float.IsNegativeInfinity(prevTime)) prevTime = times[j];
                            if (prevTime - times[j] <= chordTol) prevIndices.Add(j);
                        }
                    }

                    float nextTime = float.PositiveInfinity;
                    for (int j = i + 1; j < n; j++)
                    {
                        if (times[j] - ti > 2.5f && bars[j] > bar) break;
                        if (bars[j] == bar && staffs[j] == st && isZone[j] == zone) barIndices.Add(j);

                        float dt = times[j] - ti;
                        if (dt <= chordTol && isZone[j] == zone && (!zone || staffs[j] == st))
                            chordIndices.Add(j);
                        else if (staffs[j] == st && isZone[j] == zone && dt > chordTol && dt <= 2.0f)
                        {
                            if (float.IsPositiveInfinity(nextTime)) nextTime = times[j];
                            if (times[j] - nextTime <= chordTol) nextIndices.Add(j);
                        }
                    }

                    double modeBias = ModeSharpBias(rel, isMinor, keySig);
                    var best = cands[i][0];
                    double bestScore = double.NegativeInfinity;

                    // Identify which candidate is the "raised" (lower letter) vs "lowered" (higher letter) spelling
                    int lowLetter = cands[i][0].letter;
                    if (cands[i].Length == 2)
                    {
                        int l0 = cands[i][0].letter, l1 = cands[i][1].letter;
                        lowLetter = ((l1 - l0 + 7) % 7 == 1) ? l0 : l1;
                    }

                    foreach (var cand in cands[i])
                    {
                        bool isSharpSide = cand.letter == lowLetter;
                        double score = (isSharpSide ? modeBias : -modeBias)
                                     - EnharmonicWhitePenalty(cand.letter, cand.acc, keyAccs);

                        // 1. Outgoing melodic resolution (heavily avoid forcing a clumsy natural on the next note!)
                        foreach (int j in nextIndices)
                        {
                            int diff = notes[j].NoteNumber - pitch;
                            if (Math.Abs(diff) != 1) continue;
                            if (fixedMask[j] || pass > 0)
                            {
                                // Different letter = clean diatonic semitone (C# -> D); same letter = awkward natural (Db -> D-nat)
                                score += result[j].letter != cand.letter ? 4.8 : -5.2;
                            }
                            else
                            {
                                // Ascending chromatic (+1) favours sharp; descending (-1) favours flat
                                score += (diff > 0 == isSharpSide) ? 3.5 : -3.5;
                            }
                        }

                        // 2. Incoming melodic approach (lighter weight so passing tones follow their resolution,
                        //    while lower/upper neighbours like D -> C# -> D avoid colliding on BOTH sides)
                        foreach (int j in prevIndices)
                        {
                            int diff = pitch - notes[j].NoteNumber;
                            if (Math.Abs(diff) != 1) continue;
                            if (fixedMask[j] || pass > 0)
                                score += result[j].letter != cand.letter ? 1.8 : -1.8;
                            else
                                score += (diff > 0 == isSharpSide) ? 1.2 : -1.2;
                        }

                        // 3. Simultaneous chord harmony: prefer distinct letters and stacked-third intervals
                        foreach (int j in chordIndices)
                        {
                            if (!fixedMask[j] && pass == 0) continue;
                            int otherPitch = notes[j].NoteNumber;
                            int otherLetter = result[j].letter;
                            int semiDist = Math.Abs(otherPitch - pitch) % 12;

                            if (otherLetter == cand.letter && otherPitch != pitch)
                                score -= 4.5; // Avoid drawing two conflicting notes on the same line/space

                            if (semiDist is 3 or 4) // Minor or major 3rd -> should span 2 letters (e.g. A-C#, not A-Db)
                            {
                                int lDist = Math.Min((otherLetter - cand.letter + 7) % 7, (cand.letter - otherLetter + 7) % 7);
                                score += lDist == 2 ? 3.0 : -2.0;
                            }
                            else if (semiDist == 7) // Perfect 5th -> should span 4 letters (e.g. F#-C#, not F#-Db)
                            {
                                int lDist = Math.Min((otherLetter - cand.letter + 7) % 7, (cand.letter - otherLetter + 7) % 7);
                                score += lDist == 3 ? 2.5 : -1.5;
                            }
                        }

                        // 4. Bar-level accidental economy (keep same spelling within a bar; avoid altering a letter used diatonically)
                        foreach (int j in barIndices)
                        {
                            if (notes[j].NoteNumber % 12 == pc && j < i)
                            {
                                score += result[j].letter == cand.letter ? 2.2 : -2.2;
                            }
                            else if (fixedMask[j] && result[j].letter == cand.letter && result[j].acc != cand.acc)
                            {
                                score -= 1.0;
                            }
                        }

                        if (score > bestScore) { bestScore = score; best = cand; }
                    }

                    result[i] = best;
                }
            }

            return result;
        }

        static readonly string[] MajorKeyNames = { "Cb", "Gb", "Db", "Ab", "Eb", "Bb", "F", "C", "G", "D", "A", "E", "B", "F#", "C#" };
        static readonly string[] MinorKeyNames = { "Ab", "Eb", "Bb", "F", "C", "G", "D", "A", "E", "B", "F#", "C#", "G#", "D#", "A#" };

        public static string KeyName(int keySig, bool isMinor)
        {
            int idx = Math.Clamp(keySig, -7, 7) + 7;
            return isMinor ? $"{MinorKeyNames[idx]} min" : $"{MajorKeyNames[idx]} maj";
        }

        /// <summary>Returns the single-accidental spelling for pc if one exists; null for impossible combos (e.g. Natural on a black key).</summary>
        public static (int letter, int acc)? TrySpellWithAccidental(int pc, int forcedAcc)
        {
            for (int l = 0; l < 7; l++)
                if ((NaturalPc[l] + forcedAcc + 12) % 12 == pc)
                    return (l, forcedAcc);
            return null;
        }

        /// <summary>
        /// Contextually spells every symbol on the chart using active mid-song key signatures and optional manual SpellNote overrides,
        /// then recomputes TrebleStep, BassStep, AccidentalToDraw, and chord-zone pill labels.
        /// </summary>
        public static void ApplySpelling(Chart chart, List<(float Time, int? TargetPitch, int ForcedAcc)>? overrides = null)
        {
            // Collect non-rest, non-tied-tail symbols to spell
            var targets = new List<MusicSymbol>();
            foreach (var s in chart.Symbols)
                if (!s.IsRest && !s.IsTiedTail) targets.Add(s);

            int n = targets.Count;
            if (n > 0)
            {
                var result = new (int letter, int acc)[n];
                var cands = new (int letter, int acc)[n][];
                var fixedMask = new bool[n];
                var bars = new int[n];
                var keySigs = new int[n];
                var minors = new bool[n];

                int BarOf(float t)
                {
                    int idx = chart.Barlines.BinarySearch(t + 0.01f);
                    return idx >= 0 ? idx : Math.Max(0, ~idx - 1);
                }

                for (int i = 0; i < n; i++)
                {
                    var s = targets[i];
                    var (ks, isMin) = chart.KeyAt(s.TimeSeconds);
                    keySigs[i] = ks;
                    minors[i] = isMin;
                    bars[i] = BarOf(s.TimeSeconds);

                    int pc = ((s.MidiPitch % 12) + 12) % 12;
                    var keyAccs = KeySigAccs(ks);
                    cands[i] = CandidatesFor(pc, keyAccs);

                    // Check manual SpellNote overrides first
                    (int letter, int acc)? forced = null;
                    if (overrides != null)
                    {
                        foreach (var ov in overrides)
                        {
                            if (Math.Abs(ov.Time - s.TimeSeconds) > 0.03f) continue;
                            if (ov.TargetPitch.HasValue && ov.TargetPitch.Value != s.MidiPitch) continue;
                            forced = TrySpellWithAccidental(pc, ov.ForcedAcc); // null on e.g. Natural + black key -> ignored
                            if (forced.HasValue) break;
                        }
                    }

                    if (forced.HasValue)
                    {
                        fixedMask[i] = true;
                        result[i] = forced.Value;
                    }
                    else
                    {
                        fixedMask[i] = cands[i].Length == 1;
                        result[i] = fixedMask[i] ? cands[i][0] : Spell(s.MidiPitch, ks, isMin);
                    }
                }

                // Two contextual passes (melodic semitone resolution, chord 3rds/5ths, same-bar economy)
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (fixedMask[i]) continue;

                        var s = targets[i];
                        int ks = keySigs[i];
                        bool isMin = minors[i];
                        var keyAccs = KeySigAccs(ks);
                        int majorTonic = ((ks * 7) % 12 + 12) % 12;
                        int modeTonic = isMin ? (majorTonic + 9) % 12 : majorTonic;

                        int pitch = s.MidiPitch;
                        int pc = ((pitch % 12) + 12) % 12;
                        int rel = (pc - modeTonic + 12) % 12;
                        float ti = s.TimeSeconds;
                        bool st = s.OnBassStaff;
                        int bar = bars[i];
                        bool zone = s.IsGhost;
                        float chordTol = zone ? 0.10f : 0.025f;

                        var chordIndices = new List<int>();
                        var prevIndices = new List<int>();
                        var nextIndices = new List<int>();
                        var barIndices = new List<int>();

                        float prevTime = float.NegativeInfinity;
                        for (int j = i - 1; j >= 0; j--)
                        {
                            float tj = targets[j].TimeSeconds;
                            if (ti - tj > 2.5f && bars[j] < bar) break;
                            if (bars[j] == bar && targets[j].OnBassStaff == st && targets[j].IsGhost == zone && keySigs[j] == ks)
                                barIndices.Add(j);

                            float dt = ti - tj;
                            if (dt <= chordTol && targets[j].IsGhost == zone && (!zone || targets[j].OnBassStaff == st))
                                chordIndices.Add(j);
                            else if (targets[j].OnBassStaff == st && targets[j].IsGhost == zone && dt > chordTol && dt <= 2.0f)
                            {
                                if (float.IsNegativeInfinity(prevTime)) prevTime = tj;
                                if (prevTime - tj <= chordTol) prevIndices.Add(j);
                            }
                        }

                        float nextTime = float.PositiveInfinity;
                        for (int j = i + 1; j < n; j++)
                        {
                            float tj = targets[j].TimeSeconds;
                            if (tj - ti > 2.5f && bars[j] > bar) break;
                            if (bars[j] == bar && targets[j].OnBassStaff == st && targets[j].IsGhost == zone && keySigs[j] == ks)
                                barIndices.Add(j);

                            float dt = tj - ti;
                            if (dt <= chordTol && targets[j].IsGhost == zone && (!zone || targets[j].OnBassStaff == st))
                                chordIndices.Add(j);
                            else if (targets[j].OnBassStaff == st && targets[j].IsGhost == zone && dt > chordTol && dt <= 2.0f)
                            {
                                if (float.IsPositiveInfinity(nextTime)) nextTime = tj;
                                if (tj - nextTime <= chordTol) nextIndices.Add(j);
                            }
                        }

                        double modeBias = ModeSharpBias(rel, isMin, ks);
                        var best = cands[i][0];
                        double bestScore = double.NegativeInfinity;

                        int lowLetter = cands[i][0].letter;
                        if (cands[i].Length == 2)
                        {
                            int l0 = cands[i][0].letter, l1 = cands[i][1].letter;
                            lowLetter = ((l1 - l0 + 7) % 7 == 1) ? l0 : l1;
                        }

                        foreach (var cand in cands[i])
                        {
                            bool isSharpSide = cand.letter == lowLetter;
                            double score = (isSharpSide ? modeBias : -modeBias)
                                         - EnharmonicWhitePenalty(cand.letter, cand.acc, keyAccs);

                            foreach (int j in nextIndices)
                            {
                                int diff = targets[j].MidiPitch - pitch;
                                if (Math.Abs(diff) != 1) continue;
                                if (fixedMask[j] || pass > 0)
                                    score += result[j].letter != cand.letter ? 4.8 : -5.2;
                                else
                                    score += (diff > 0 == isSharpSide) ? 3.5 : -3.5;
                            }

                            foreach (int j in prevIndices)
                            {
                                int diff = pitch - targets[j].MidiPitch;
                                if (Math.Abs(diff) != 1) continue;
                                if (fixedMask[j] || pass > 0)
                                    score += result[j].letter != cand.letter ? 1.8 : -1.8;
                                else
                                    score += (diff > 0 == isSharpSide) ? 1.2 : -1.2;
                            }

                            foreach (int j in chordIndices)
                            {
                                if (!fixedMask[j] && pass == 0) continue;
                                int otherPitch = targets[j].MidiPitch;
                                int otherLetter = result[j].letter;
                                int semiDist = Math.Abs(otherPitch - pitch) % 12;

                                if (otherLetter == cand.letter && otherPitch != pitch) score -= 4.5;
                                if (semiDist is 3 or 4)
                                {
                                    int lDist = Math.Min((otherLetter - cand.letter + 7) % 7, (cand.letter - otherLetter + 7) % 7);
                                    score += lDist == 2 ? 3.0 : -2.0;
                                }
                                else if (semiDist == 7)
                                {
                                    int lDist = Math.Min((otherLetter - cand.letter + 7) % 7, (cand.letter - otherLetter + 7) % 7);
                                    score += lDist == 3 ? 2.5 : -1.5;
                                }
                            }

                            foreach (int j in barIndices)
                            {
                                if (((targets[j].MidiPitch % 12) + 12) % 12 == pc && j < i)
                                    score += result[j].letter == cand.letter ? 2.2 : -2.2;
                                else if (fixedMask[j] && result[j].letter == cand.letter && result[j].acc != cand.acc)
                                    score -= 1.0;
                            }

                            if (score > bestScore) { bestScore = score; best = cand; }
                        }

                        result[i] = best;
                    }
                }

                for (int i = 0; i < n; i++)
                {
                    var s = targets[i];
                    var (letter, absAcc) = result[i];
                    s.Letter = letter;
                    s.SpelledAccidental = absAcc;
                    (s.TrebleStep, s.BassStep) = StepsFromSpelling(s.MidiPitch, letter, absAcc);
                }
            }

            // Recompute bar-by-bar & key-change AccidentalToDraw across the whole chart
            int curKey = chart.KeySignature;
            int[] curKeyAccs = KeySigAccs(curKey);
            int[][] activeAccs = { (int[])curKeyAccs.Clone(), (int[])curKeyAccs.Clone() };
            int currentBar = 0;
            int nextKeyIdx = 0;
            while (nextKeyIdx < chart.KeyChanges.Count && chart.KeyChanges[nextKeyIdx].TimeSeconds <= 0.01f)
                nextKeyIdx++;

            foreach (var s in chart.Symbols)
            {
                if (s.IsRest) continue;

                bool resetAccs = false;
                while (currentBar < chart.Barlines.Count && s.TimeSeconds >= chart.Barlines[currentBar] - 0.01f)
                {
                    currentBar++;
                    resetAccs = true;
                }
                while (nextKeyIdx < chart.KeyChanges.Count && s.TimeSeconds >= chart.KeyChanges[nextKeyIdx].TimeSeconds - 0.01f)
                {
                    curKey = chart.KeyChanges[nextKeyIdx].KeySig;
                    curKeyAccs = KeySigAccs(curKey);
                    nextKeyIdx++;
                    resetAccs = true;
                }
                if (resetAccs)
                {
                    activeAccs[0] = (int[])curKeyAccs.Clone();
                    activeAccs[1] = (int[])curKeyAccs.Clone();
                }

                if (s.IsTiedTail && s.HeadNote != null)
                {
                    s.Letter = s.HeadNote.Letter;
                    s.SpelledAccidental = s.HeadNote.SpelledAccidental;
                    s.TrebleStep = s.HeadNote.TrebleStep;
                    s.BassStep = s.HeadNote.BassStep;
                    s.AccidentalToDraw = 0;
                    s.KeyImpliedAccidental = 0;   // the hint belongs to the head note only
                    continue;
                }

                int staff = s.OnBassStaff ? 1 : 0;
                var accs = activeAccs[staff];
                if (accs[s.Letter] != s.SpelledAccidental)
                {
                    s.AccidentalToDraw = s.SpelledAccidental == 0 ? 2 : s.SpelledAccidental;
                    accs[s.Letter] = s.SpelledAccidental;
                }
                else
                {
                    s.AccidentalToDraw = 0;
                }

                // Sharp/flat that isn't written because the key signature supplies it (e.g. F# in G major written as F)
                s.KeyImpliedAccidental = s.AccidentalToDraw == 0 && s.SpelledAccidental != 0 && curKeyAccs[s.Letter] == s.SpelledAccidental
                    ? s.SpelledAccidental : 0;
            }
        }
    }

    static class LevelLoader
    {
        // ------------------------------------------------------------------
        //  MIDI -> sheet music
        // ------------------------------------------------------------------
        /// <summary>Reads the level's "Triplets" setting from its JSON ("Auto" unless it says "Off").</summary>
        public static bool TripletsEnabled(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return true;
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(json, null,
                    new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip });
                string? v = node?["Triplets"]?.ToString();
                return !string.Equals(v?.Trim(), "Off", StringComparison.OrdinalIgnoreCase);
            }
            catch { return true; }
        }

        public static Chart LoadChart(string midiPath, List<string> warnings, bool detectTriplets = true)
        {
            MidiFile? midi = null;
            if (File.Exists(midiPath))
            {
                try { midi = MidiFile.Read(midiPath); }
                catch (Exception ex) { warnings.Add($"Could not read {Path.GetFileName(midiPath)}: {ex.Message}"); }
            }
            else warnings.Add($"No MIDI file at {midiPath}");

            return BuildChart(midi, warnings, detectTriplets);
        }

        public static Chart LoadChart(MidiFile midi, List<string> warnings, bool detectTriplets = true) =>
            BuildChart(midi, warnings, detectTriplets);

        static Chart BuildChart(MidiFile? midi, List<string> warnings, bool detectTriplets)
        {
            var chart = new Chart { DetectTriplets = detectTriplets };
            List<Note> notes = new();
            if (midi != null)
            {
                chart.HasMidi = true;
                chart.Tempo = midi.GetTempoMap();
                notes = midi.GetNotes().OrderBy(n => n.Time).ThenBy(n => n.NoteNumber).ToList();

                var midiKeys = midi.GetTimedEvents()
                    .Where(te => te.Event is KeySignatureEvent)
                    .OrderBy(te => te.Time)
                    .Select(te => (Time: chart.TicksToSeconds(te.Time), Evt: (KeySignatureEvent)te.Event))
                    .ToList();

                if (midiKeys.Count > 0)
                {
                    for (int k = 0; k < midiKeys.Count; k++)
                    {
                        float tStart = midiKeys[k].Time;
                        float tEnd = k + 1 < midiKeys.Count ? midiKeys[k + 1].Time : float.MaxValue;
                        int ks = Math.Clamp((int)midiKeys[k].Evt.Key, -7, 7);
                        var segNotes = notes.Where(n => { float nt = chart.TicksToSeconds(n.Time); return nt >= tStart - 0.01f && nt < tEnd; }).ToList();
                        bool isMin = StaffMath.DetectMinor(segNotes.Count > 0 ? segNotes : notes, ks, midiKeys[k].Evt.Scale);

                        if (chart.MidiKeyChanges.Count > 0 && Math.Abs(chart.MidiKeyChanges[^1].TimeSeconds - tStart) < 0.02f)
                            chart.MidiKeyChanges[^1] = (tStart, ks, isMin);
                        else
                            chart.MidiKeyChanges.Add((tStart, ks, isMin));
                    }
                    chart.MidiKeySignature = chart.MidiKeyChanges[0].KeySig;
                    chart.MidiIsMinor = chart.MidiKeyChanges[0].IsMinor;
                }
                else
                {
                    chart.MidiKeySignature = 0;
                    chart.MidiIsMinor = StaffMath.DetectMinor(notes, 0, null);
                }

                chart.KeySignature = chart.MidiKeySignature;
                chart.IsMinor = chart.MidiIsMinor;
                chart.KeyChanges = new List<(float, int, bool)>(chart.MidiKeyChanges);
            }

            var ts = chart.Tempo.GetTimeSignatureAtTime(new MidiTimeSpan(0));
            chart.TimeSigNum = ts.Numerator;
            chart.TimeSigDen = ts.Denominator;

            // Two bars of count-in before the music starts
            chart.LeadIn = chart.TicksToSeconds(chart.BarBeatToTicks(3, 1));

            const int MaxBars = 4000;
            long lastTick = notes.Count > 0 ? notes.Max(n => n.Time + n.Length) : chart.BarBeatToTicks(9, 1);
            for (int bar = 0; bar < MaxBars; bar++)
            {
                long tick = chart.BarBeatToTicks(bar + 1, 1);
                chart.Barlines.Add(chart.TicksToSeconds(tick));
                // Stop at the first barline at or after the last note ends. The trailing rests fill the last bar
                // up to exactly this point, so the final (double) barline now sits after them, not before them.
                if (tick >= lastTick) break;
                for (int b = 0; b < chart.TimeSigNum; b++)
                    chart.BeatTimes.Add(chart.BarBeatToSeconds(bar + 1, b + 1));
            }
            if (chart.Barlines.Count >= MaxBars)
                warnings.Add($"MIDI exceeded {MaxBars} bars and was truncated.");
            chart.LastMusicTime = chart.TicksToSeconds(lastTick);

            BuildSymbols(chart, notes);
            return chart;
        }

        static void GetSymbolDetails(double fraction, out SymbolType type, out bool dotted)
        {
            dotted = false;
            if (fraction >= 0.875) type = SymbolType.Whole;
            else if (fraction >= 0.625) { type = SymbolType.Half; dotted = true; }
            else if (fraction >= 0.4375) type = SymbolType.Half;
            else if (fraction >= 0.3125) { type = SymbolType.Quarter; dotted = true; }
            else if (fraction >= 0.21875) type = SymbolType.Quarter;
            else if (fraction >= 0.15625) { type = SymbolType.Eighth; dotted = true; }
            else if (fraction >= 0.09375) type = SymbolType.Eighth;
            else type = SymbolType.Sixteenth;
        }

        // MIDI channels as shown in a DAW (1-based):
        //   1 = treble voice, 2 = treble chord zones, 3 = bass chord zones, 4 = bass voice.
        // DryWetMidi numbers channels from 0, so these are 0, 1, 2, 3 in code.
        const int TrebleVoiceChannel = 0, TrebleZoneChannel = 1, BassZoneChannel = 2, BassVoiceChannel = 3;

        /// <summary>True when the song has a separate bass voice on channel 4, so channel 1 is only the treble stave.</summary>
        static bool hasBassVoice;

        /// <summary>
        /// Which stave a MIDI note belongs to. If the song has a bass voice (channel 4), channel 1 is always treble,
        /// even below middle C. Older one-channel songs keep the old rule (below middle C = bass).
        /// </summary>
        static bool IsBassStaff(Note n) => (int)n.Channel switch
        {
            TrebleZoneChannel => false,
            BassZoneChannel or BassVoiceChannel => true,
            TrebleVoiceChannel => false,
            _ => n.NoteNumber < 60,
        };
        static void BuildSymbols(Chart chart, List<Note> notes)
        {
            hasBassVoice = notes.Any(n => (int)n.Channel == BassVoiceChannel);
            var tempo = chart.Tempo;
            int keySig = chart.KeySignature;
            long ticksPerWhole = 4L * ((TicksPerQuarterNoteTimeDivision)tempo.TimeDivision).TicksPerQuarterNote;

            // ---------------- Triplets ----------------
            // MIDI has no tuplet marker (Logic's "/12" is only its quantise grid, it isn't saved in the file), so
            // triplets are found from the timing. A note that starts or ends on a third of a beat (and not on a
            // straight subdivision) makes the beats it covers a triplet span. Notes and rests inside a span are
            // written with their 3-in-the-time-of-2 value (160 ticks at 480 per beat = a triplet quaver).
            // The real timing (TimeSeconds/DurationSeconds) is never changed, only how the notes are drawn.
            chart.Tuplets.Clear();
            long beatTicks = Math.Max(1, ticksPerWhole / Math.Max(1, chart.TimeSigDen));
            double tripUnit = beatTicks / 6.0, tol = beatTicks / 48.0;
            bool OnGrid(long x, double unit) => Math.Abs(x - Math.Round(x / unit) * unit) <= tol;
            bool TripletOnly(long x) => OnGrid(x, tripUnit) && !OnGrid(x, beatTicks / 8.0);
            bool IsZoneNote(Note n) => n.Channel == TrebleZoneChannel || n.Channel == BassZoneChannel;
            var spans = new[] { new List<(long Start, long End)>(), new List<(long Start, long End)>() };
            if (chart.DetectTriplets)
            {
                for (int k = 0; k < 2; k++)
                {
                    var raw = new List<(long Start, long End)>();
                    foreach (var n in notes)
                    {
                        if (IsZoneNote(n) || (IsBassStaff(n) ? 1 : 0) != k) continue;
                        long end = n.Time + n.Length;
                        bool shortNote = n.Length < 2 * beatTicks + tol;
                        if (!TripletOnly(n.Time) && !(shortNote && TripletOnly(end))) continue;
                        long s0 = (long)((n.Time + tol) / beatTicks) * beatTicks;
                        long e0 = shortNote ? (long)Math.Ceiling((end - tol) / beatTicks) * beatTicks : s0 + beatTicks;
                        raw.Add((s0, Math.Max(e0, s0 + beatTicks)));
                    }
                    raw.Sort();
                    foreach (var r in raw)
                    {
                        if (spans[k].Count > 0 && r.Start < spans[k][^1].End)
                            spans[k][^1] = (spans[k][^1].Start, Math.Max(spans[k][^1].End, r.End));
                        else spans[k].Add(r);
                    }
                }
            }
            (long Start, long End)? SpanAt(int k, long x)
            {
                foreach (var sp in spans[k]) if (x >= sp.Start && x < sp.End) return sp;
                return null;
            }

            // Rests for one stave. Inside a triplet span the rests are triplet rests (crotchet, quaver or semiquaver
            // triplet), outside it the usual straight rests.
            void Rests(long from, long to, int k)
            {
                bool bassR = k == 1;
                if (spans[k].Count == 0) { AddRests(chart, from, to, bassR, ticksPerWhole); return; }
                long SnapT(long x) => (long)Math.Round(Math.Round(x / tripUnit) * tripUnit);
                var fSpan = SpanAt(k, from);
                var tSpan = SpanAt(k, to);
                bool fT = fSpan != null && TripletOnly(from);
                bool tT = tSpan != null && TripletOnly(to);
                long f = fT ? SnapT(from) : from, t = tT ? SnapT(to) : to;
                if (t <= f) return;
                long head = f, tail = t;
                if (fT) { head = Math.Min(t, fSpan!.Value.End); TripletRests(f, head, bassR); }
                if (tT && t > head) { tail = Math.Max(head, tSpan!.Value.Start); TripletRests(tail, t, bassR); }
                if (tail > head) AddRests(chart, head, tail, bassR, ticksPerWhole);
            }
            void TripletRests(long a, long b, bool bassR)
            {
                long pos = a;
                while (b - pos >= tripUnit - tol)
                {
                    int units = (int)Math.Round((b - pos) / tripUnit);
                    int u = units >= 4 ? 4 : units >= 2 ? 2 : 1;
                    long len = (long)Math.Round(u * tripUnit);
                    var type = u == 4 ? SymbolType.Quarter : u == 2 ? SymbolType.Eighth : SymbolType.Sixteenth;
                    AddRest(chart, pos, Math.Min(b, pos + len), type, false, bassR).IsTriplet = true;
                    pos += len;
                }
            }

            int[] keySigAccs = StaffMath.KeySigAccs(keySig);
            var spellings = StaffMath.SpellNotes(notes, chart, IsBassStaff);

            long[] staffTick = { 0, 0 };
            bool[] staffUsed = { false, false };
            int[][] activeAccs = { (int[])keySigAccs.Clone(), (int[])keySigAccs.Clone() };
            int currentBar = 0;

            for (int ni = 0; ni < notes.Count; ni++)
            {
                var note = notes[ni];
                int staff = IsBassStaff(note) ? 1 : 0;
                bool onBass = staff == 1;
                float t = chart.TicksToSeconds(note.Time);
                while (currentBar < chart.Barlines.Count && t >= chart.Barlines[currentBar] - 0.01f)
                {
                    activeAccs[0] = (int[])keySigAccs.Clone();
                    activeAccs[1] = (int[])keySigAccs.Clone();
                    currentBar++;
                }

                // Rest between this stave's previous note and this one (notes on the other stave don't fill the gap)
                if (note.Time > staffTick[staff])
                    Rests(staffTick[staff], note.Time, staff);
                staffTick[staff] = Math.Max(staffTick[staff], note.Time + note.Length);
                staffUsed[staff] = true;

                int pitch = note.NoteNumber;
                int pitchClass = pitch % 12;
                var (letter, absAcc) = spellings[ni];
                int accToDraw = 0;
                var accs = activeAccs[staff];
                if (accs[letter] != absAcc)
                {
                    accToDraw = absAcc == 0 ? 2 : absAcc;
                    accs[letter] = absAcc;
                }
                var (trebleStep, bassStep) = StaffMath.StepsFromSpelling(pitch, letter, absAcc);

                var bb = TimeConverter.ConvertTo<BarBeatFractionTimeSpan>(note.Time, tempo);
                long beatId = bb.Bars * 1000 + (long)bb.Beats;

                float lenSec = (float)(note.LengthAs<MetricTimeSpan>(tempo).TotalMicroseconds / 1_000_000.0);
                var musical = note.LengthAs<MusicalTimeSpan>(tempo);
                double wholeNotes = (double)musical.Numerator / musical.Denominator;
                GetSymbolDetails(wholeNotes, out var nType, out bool nDotted);

                // Triplet note: written value is 3/2 of the real one (a third of a beat is drawn as a quaver)
                bool isTriplet = !IsZoneNote(note) && SpanAt(staff, note.Time) != null && OnGrid(note.Time, tripUnit)
                                 && !(OnGrid(note.Time, beatTicks) && OnGrid(note.Length, beatTicks));
                if (isTriplet)
                {
                    long units = Math.Max(1, (long)Math.Round(note.Length / tripUnit));
                    GetSymbolDetails(units * (beatTicks / 4.0) / ticksPerWhole, out nType, out nDotted);
                }

                // Channels 2 and 3 (index 1 and 2) are chord ("comping") zones, shown as ghost notes
                if (note.Channel == TrebleZoneChannel || note.Channel == BassZoneChannel)
                {
                    bool isBass = note.Channel == BassZoneChannel;
                    var zone = chart.Zones.FirstOrDefault(z => z.IsBass == isBass && Math.Abs(z.StartTime - t) < 0.1f);
                    if (zone != null)
                    {
                        zone.PitchClasses.Add(pitchClass);
                        zone.EndTime = Math.Max(zone.EndTime, t + lenSec);
                    }
                    else
                    {
                        chart.Zones.Add(new CompingZone { StartTime = t, EndTime = t + lenSec, IsBass = isBass, PitchClasses = { pitchClass } });
                    }

                    if (wholeNotes >= 1.8)
                    {
                        float half = lenSec / 2f;
                        chart.Symbols.Add(new MusicSymbol
                        {
                            TimeSeconds = t, DurationSeconds = half, MidiPitch = pitch, Type = SymbolType.Whole, OnBassStaff = onBass,
                            IsGhost = true, HasTie = true, TieDurationSeconds = half,
                            TrebleStep = trebleStep, BassStep = bassStep, AccidentalToDraw = accToDraw, BeatID = beatId,
                            Letter = letter, SpelledAccidental = absAcc,
                        });
                        chart.Symbols.Add(new MusicSymbol
                        {
                            TimeSeconds = t + half, DurationSeconds = half, MidiPitch = pitch, Type = SymbolType.Whole, OnBassStaff = onBass,
                            IsGhost = true, TrebleStep = trebleStep, BassStep = bassStep, BeatID = beatId + 1000,
                            Letter = letter, SpelledAccidental = absAcc,
                        });
                    }
                    else
                    {
                        chart.Symbols.Add(new MusicSymbol
                        {
                            TimeSeconds = t, DurationSeconds = lenSec, MidiPitch = pitch, Type = nType, IsDotted = nDotted, OnBassStaff = onBass,
                            IsGhost = true, TrebleStep = trebleStep, BassStep = bassStep, AccidentalToDraw = accToDraw, BeatID = beatId,
                            Letter = letter, SpelledAccidental = absAcc,
                        });
                    }
                    continue;
                }

                // --- SPLIT NOTES ACROSS BARLINES ---
                float currentT = t;
                float remainingSec = lenSec;
                int currentAcc = accToDraw;
                bool isFirstChunk = true;
                MusicSymbol? headNote = null;

                while (remainingSec > 0.01f)
                {
                    float nextBarline = chart.Barlines.FirstOrDefault(b => b > currentT + 0.02f);
                    float chunkSec = remainingSec;
                    bool tied = false;

                    if (nextBarline > 0 && nextBarline < currentT + remainingSec - 0.02f)
                    {
                        chunkSec = nextBarline - currentT;
                        tied = true; 
                    }

                    double chunkWhole = (chunkSec / chart.SecondsPerBeat(currentT)) / chart.TimeSigDen;
                    
                    // --- Counteract triplet time compression so they draw correctly ---
                    if (isTriplet) chunkWhole *= 1.5; 
                    
                    GetSymbolDetails(chunkWhole, out var chunkType, out bool chunkDotted);

                    var chunk = new MusicSymbol
                    {
                        TimeSeconds = currentT, DurationSeconds = chunkSec, MidiPitch = pitch,
                        Type = chunkType, IsDotted = chunkDotted, OnBassStaff = onBass,
                        TrebleStep = trebleStep, BassStep = bassStep, AccidentalToDraw = currentAcc, BeatID = beatId,
                        IsTriplet = isTriplet, HasTie = tied, TieDurationSeconds = chunkSec,
                        IsTiedTail = !isFirstChunk,
                        HeadNote = headNote
                    };

                    if (isFirstChunk) headNote = chunk;
                    else headNote?.TiedTails.Add(chunk);
                    
                    chart.Symbols.Add(chunk);

                    currentT += chunkSec;
                    remainingSec -= chunkSec;
                    currentAcc = 0; 
                    isFirstChunk = false;
                }

                
            }

            // Fill each stave with rests up to the end of the last bar, so both staves finish together.
            long songEnd = Math.Max(staffTick[0], staffTick[1]);
            for (int bar = 1; bar <= 4000; bar++)
            {
                long tick = chart.BarBeatToTicks(bar, 1);
                if (tick >= songEnd) { songEnd = tick; break; }
            }
            for (int staff = 0; staff < 2; staff++)
                if (staffUsed[staff] && staffTick[staff] < songEnd)
                    Rests(staffTick[staff], songEnd, staff);

            // Rests and tied ghost notes were added out of order, so sort once (stable).
            chart.Symbols = chart.Symbols.OrderBy(s => s.TimeSeconds).ToList();

            // One tuplet group per triplet span (per stave), holding its triplet notes and rests
            for (int k = 0; k < 2; k++)
                foreach (var sp in spans[k])
                {
                    float a = chart.TicksToSeconds(sp.Start) - 0.005f, b = chart.TicksToSeconds(sp.End) - 0.005f;
                    var members = chart.Symbols.Where(x => x.IsTriplet && !x.IsGhost && x.OnBassStaff == (k == 1)
                                                           && x.TimeSeconds >= a && x.TimeSeconds < b).ToList();
                    if (members.Count > 0) chart.Tuplets.Add(new TupletGroup { Members = members, OnBass = k == 1 });
                }
            StaffMath.ApplySpelling(chart);
            foreach (var zone in chart.Zones)
            {
                zone.ChordName = IdentifyChord(zone.PitchClasses);
                // The notes that make up the chord, lowest first, with their spelled names for the zone's note pills
                zone.Tones = chart.Symbols
                    .Where(s => s.IsGhost && s.OnBassStaff == zone.IsBass && Math.Abs(s.TimeSeconds - zone.StartTime) < 0.1f)
                    .GroupBy(s => s.MidiPitch).Select(g => g.First())
                    .OrderBy(s => s.MidiPitch)
                    .Select(s => (s, NoteName(s.Letter, s.SpelledAccidental)))
                    .ToList();
            }
            chart.PlayableCount = chart.Symbols.Count(s => s.IsPlayable);

            // A treble rest that happens while bass notes are playing would sit on top of them when there's only one
            // stave, so it only fades in once the bass clef (second stave) is showing.
            var bassNotes = chart.Symbols.Where(s => s.OnBassStaff && !s.IsRest).ToList();
            foreach (var r in chart.Symbols.Where(s => s.IsRest && !s.OnBassStaff))
            {
                float end = r.TimeSeconds + r.DurationSeconds - 0.01f;
                r.HideWhenSingleStave = bassNotes.Any(n => n.TimeSeconds < end && n.TimeSeconds + n.DurationSeconds > r.TimeSeconds + 0.01f);
            }

            // Chords and beams are grouped per stave, so a treble note and a bass note on the same beat never share a
            // stem, and eighth notes are never beamed across the two staves. Ghost notes are never beamed.
            int chordId = 0, beamId = 0;
            float[] lastTime = { -999f, -999f };
            long[] lastBeat = { -1, -1 };
            int[] chordOf = { 0, 0 }, beamOf = { 0, 0 };
            foreach (var s in chart.Symbols.Where(s => s.IsPlayable))
            {
                int k = s.OnBassStaff ? 1 : 0;
                if (Math.Abs(s.TimeSeconds - lastTime[k]) > 0.02f) { chordOf[k] = ++chordId; lastTime[k] = s.TimeSeconds; }
                s.ChordID = chordOf[k];

                if (s.Type is SymbolType.Eighth or SymbolType.Sixteenth)
                {
                    if (s.BeatID != lastBeat[k]) { beamOf[k] = ++beamId; lastBeat[k] = s.BeatID; }
                    s.BeamGroupID = beamOf[k];
                }
                else lastBeat[k] = -1;
            }
            
            // Default stems for a single stave; the game redoes this once it knows when the bass clef is on.
            LayoutStems(chart, _ => false);
        }

        /// <summary>
        /// Adds rests to one stave between two ticks. Rests are split at barlines (an empty bar is one whole rest),
        /// and what's left inside a bar is broken into the largest standard rests that fit.
        /// </summary>
        static void AddRests(Chart chart, long from, long to, bool onBass, long ticksPerWhole)
        {
            long minRest = ticksPerWhole / 16;   // anything shorter is just MIDI timing slop
            // Rest values in whole notes, largest first (dotted values included)
            double[] values = { 1, 0.75, 0.5, 0.375, 0.25, 0.1875, 0.125, 0.09375, 0.0625 };

            // Snap both ends to the nearest semiquaver, so a note released a few ticks early (very common in
            // recorded or exported MIDI) still gives a rest that starts on the beat.
            long snap = Math.Max(1, ticksPerWhole / 16);
            from = (long)Math.Round(from / (double)snap) * snap;
            to = (long)Math.Round(to / (double)snap) * snap;

            long pos = from;
            while (to - pos >= minRest)
            {
                // End of the bar containing pos
                var bb = TimeConverter.ConvertTo<BarBeatTicksTimeSpan>(pos, chart.Tempo);
                long barEnd = chart.BarBeatToTicks((int)bb.Bars + 2, 1);
                long barStart = chart.BarBeatToTicks((int)bb.Bars + 1, 1);
                long segEnd = Math.Min(to, barEnd);

                if (pos == barStart && segEnd == barEnd)
                {
                    // A whole empty bar is always a whole rest, whatever the time signature
                    AddRest(chart, pos, barEnd, SymbolType.Whole, false, onBass);
                    pos = barEnd;
                    continue;
                }

                long remaining = segEnd - pos;
                if (remaining < minRest) { pos = segEnd; continue; }
                // Rests line up with the beat, like printed music: a half rest only starts on beat 1 or 3 (in 4/4),
                // a dotted rest only where it doesn't hide the next strong beat. So 3 beats of rest from beat 2 is
                // written quarter + half, not one dotted half.
                long offset = pos - barStart;
                long len = 0; double value = 0.0625;
                foreach (bool strict in new[] { true, false })   // second pass: MIDI slightly off the grid, just fit
                {
                    foreach (double v in values)
                    {
                        long ticks = (long)Math.Round(v * ticksPerWhole);
                        if (ticks > remaining) continue;
                        bool dottedValue = v is 0.75 or 0.375 or 0.1875 or 0.09375;
                        long grid = dottedValue ? ticks / 3 * 4 : ticks;   // dotted: aligned to twice the undotted value
                        if (strict && grid > 0 && offset % grid != 0) continue;
                        len = ticks; value = v; break;
                    }
                    if (len > 0) break;
                }
                if (len == 0) { pos = segEnd; continue; }
                GetSymbolDetails(value, out var type, out bool dotted);
                AddRest(chart, pos, pos + len, type, dotted, onBass);
                pos += len;
            }
        }

        static MusicSymbol AddRest(Chart chart, long from, long to, SymbolType type, bool dotted, bool onBass)
        {
            float start = chart.TicksToSeconds(from);
            var rest = new MusicSymbol
            {
                TimeSeconds = start, DurationSeconds = chart.TicksToSeconds(to) - start,
                IsRest = true, Type = type, IsDotted = dotted, OnBassStaff = onBass
            };
            chart.Symbols.Add(rest);
            return rest;
        }

        /// <summary>Merges MIDI key changes with JSON KeyChange + SpellNote overrides and refreshes all note spellings and chord pills.</summary>
        public static void ApplyNotationOverrides(Chart chart, LevelData level, Func<LevelEvent, bool> appliesToDiff)
        {
            var mergedKeys = new List<(float TimeSeconds, int KeySig, bool IsMinor)>(chart.MidiKeyChanges);
            var spellOverrides = new List<(float Time, int? TargetPitch, int ForcedAcc)>();

            foreach (var ge in level.Events)
            {
                var e = ge.Data;
                if (!appliesToDiff(e)) continue;

                if (e.EventType == "KeyChange" && e.KeySignature.HasValue)
                {
                    int ks = Math.Clamp(e.KeySignature.Value, -7, 7);
                    bool isMin = e.IsMinor ?? false;
                    // Replace any MIDI key change at the exact same beat
                    mergedKeys.RemoveAll(k => Math.Abs(k.TimeSeconds - e.TimeSeconds) < 0.03f);
                    mergedKeys.Add((e.TimeSeconds, ks, isMin));
                }
                else if (e.EventType == "SpellNote" && !string.IsNullOrWhiteSpace(e.Accidental))
                {
                    int acc = e.Accidental.Trim().ToLowerInvariant() switch
                    {
                        "sharp" or "#" => 1,
                        "flat" or "b"  => -1,
                        _              => 0
                    };
                    spellOverrides.Add((e.TimeSeconds, e.TargetPitch, acc));
                }
            }

            mergedKeys.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
            chart.KeyChanges = mergedKeys;

            if (mergedKeys.Count > 0 && mergedKeys[0].TimeSeconds <= 0.02f)
            {
                chart.KeySignature = mergedKeys[0].KeySig;
                chart.IsMinor = mergedKeys[0].IsMinor;
            }
            else
            {
                chart.KeySignature = chart.MidiKeySignature;
                chart.IsMinor = chart.MidiIsMinor;
            }

            StaffMath.ApplySpelling(chart, spellOverrides.Count > 0 ? spellOverrides : null);

            // Refresh chord-zone pill labels with the updated spellings
            foreach (var zone in chart.Zones)
            {
                zone.Tones = chart.Symbols
                    .Where(s => s.IsGhost && s.OnBassStaff == zone.IsBass && Math.Abs(s.TimeSeconds - zone.StartTime) < 0.1f)
                    .GroupBy(s => s.MidiPitch).Select(g => g.First())
                    .OrderBy(s => s.MidiPitch)
                    .Select(s => (s, NoteName(s.Letter, s.SpelledAccidental)))
                    .ToList();
            }
        }

        /// <summary>
        /// Works out stem directions and builds the beams.
        /// With one stave, the usual rule applies: notes above the middle line point down, below it point up.
        /// While the bass clef is showing, every treble stem points up and every bass stem points down, so stems
        /// never reach into the gap between the staves and you can always tell which stave a note belongs to.
        /// Each chord gets a single stem drawn from its far note through to the note nearest the stem's tip.
        /// </summary>
        public static void LayoutStems(Chart chart, Func<float, bool> bassClefOnAt)
        {
            bool StemDown(IEnumerable<MusicSymbol> notes, MusicSymbol first) =>
                bassClefOnAt(first.TimeSeconds) ? first.OnBassStaff : notes.Average(s => s.TrebleStep) < 4;

            foreach (var chord in chart.Symbols.Where(s => s.IsPlayable).GroupBy(s => s.ChordID))
            {
                var list = chord.ToList();
                bool down = StemDown(list, list[0]);
                // The stem tip end: lowest note for stems down, highest for stems up. The stem starts at the other end.
                var near = down ? list.MinBy(s => s.MidiPitch)! : list.MaxBy(s => s.MidiPitch)!;
                var far = down ? list.MaxBy(s => s.MidiPitch)! : list.MinBy(s => s.MidiPitch)!;
                foreach (var s in list)
                {
                    s.IsStemDown = down;
                    s.DrawsStem = s == near;
                    s.StemFrom = s == near ? far : null;
                }
            }

            chart.Beams.Clear();
            foreach (var group in chart.Symbols.Where(s => s.BeamGroupID != -1).GroupBy(s => s.BeamGroupID))
            {
                var list = group.ToList();
                // A beam needs at least two different note times; otherwise it's a flagged note.
                if (list.Select(s => s.TimeSeconds).Distinct().Count() < 2) { foreach (var s in list) s.BeamGroupID = -1; continue; }
                bool down = StemDown(list, list[0]);
                foreach (var s in list) { s.IsStemDown = down; s.DrawsStem = false; }
                // For each chord: the note nearest the beam sets the beam height, the far note is where the stem starts.
                var chords = list.GroupBy(s => s.ChordID).OrderBy(g => g.First().TimeSeconds).ToList();
                chart.Beams.Add(new BeamGroup
                {
                    Notes = chords.Select(g => down ? g.MinBy(s => s.MidiPitch)! : g.MaxBy(s => s.MidiPitch)!).ToList(),
                    FarNotes = chords.Select(g => down ? g.MaxBy(s => s.MidiPitch)! : g.MinBy(s => s.MidiPitch)!).ToList(),
                    HasSixteenths = list.Any(s => s.Type == SymbolType.Sixteenth),
                    StemDown = down
                });
            }
        }

        /// <summary>Letter name with accidental, spelled for the key (e.g. "F#" in D major, "Bb" in F major).</summary>
        static string NoteName(int letter, int acc) =>
            "CDEFGAB"[letter] + (acc > 0 ? "#" : acc < 0 ? "b" : "");

        public static string IdentifyChord(HashSet<int> pitches)
        {
            if (pitches.Count == 0) return "FREESTYLE";
            string[] names = { "C", "C#", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B" };
            if (pitches.Count == 1) return names[pitches.First()];

            (int[] shape, string suffix)[] shapes =
            {
                (new[] { 0, 4, 7 }, ""), (new[] { 0, 3, 7 }, "m"), (new[] { 0, 4, 7, 10 }, "7"),
                (new[] { 0, 3, 7, 10 }, "m7"), (new[] { 0, 4, 7, 11 }, "maj7"), (new[] { 0, 2, 4, 7 }, "add9"),
                (new[] { 0, 5, 7 }, "sus4"), (new[] { 0, 2, 7 }, "sus2"), (new[] { 0, 7 }, "5"),
                (new[] { 0, 3, 6 }, "dim"), (new[] { 0, 4, 8 }, "aug"), (new[] { 0, 3, 6, 9 }, "dim7"),
                (new[] { 0, 3, 6, 10 }, "m7b5"), (new[] { 0, 4, 7, 9 }, "6"),
            };
            foreach (int root in pitches.OrderBy(p => p))
            {
                var intervals = pitches.Select(p => (p - root + 12) % 12).OrderBy(i => i).ToArray();
                foreach (var (shape, suffix) in shapes)
                    if (intervals.SequenceEqual(shape)) return names[root] + suffix;
            }
            return "FREESTYLE";
        }

        // ------------------------------------------------------------------
        //  JSON -> events and decorations
        // ------------------------------------------------------------------
        public static LevelData LoadLevel(string? json, Chart chart, Func<string?, Raylib_cs.Texture2D> textureLookup)
        {
            var data = new LevelData();
            if (string.IsNullOrWhiteSpace(json)) return data;

            JsonObject? root;
            try { root = JsonNode.Parse(json, null, LevelJson.Document) as JsonObject; }
            catch (Exception ex) { data.Warnings.Add("Level JSON is invalid: " + ex.Message); return data; }
            if (root == null) { data.Warnings.Add("Level JSON must be an object."); return data; }

            // Read the header without the events, then each event on its own so one bad event can't break the level.
            var header = (JsonObject)root.DeepClone();
            header.Remove("Events");
            try { data.Config = header.Deserialize<LevelConfig>(LevelJson.Read) ?? new LevelConfig(); }
            catch (Exception ex) { data.Warnings.Add("Level header: " + ex.Message); }

            var events = new List<LevelEvent>();
            if (root["Events"] is JsonArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    try
                    {
                        var evt = arr[i]?.Deserialize<LevelEvent>(LevelJson.Read);
                        if (evt == null) continue;
                        evt.SourceIndex = i;
                        events.Add(evt);
                    }
                    catch (Exception ex) { data.Warnings.Add($"Event {i}: {ex.Message}"); }
                }
            }
            data.Config.Events = events;

            foreach (var evt in events)
            {
                try { ResolveTiming(evt, chart); }
                catch (Exception ex) { data.Warnings.Add($"Event {evt.SourceIndex} timing: {ex.Message}"); continue; }

                switch (evt.EventType)
                {
                    case "SpawnDecoration":
                    case "SpawnArrow":
                    case "SpawnText":
                        data.Decorations.Add(CreateDecoration(evt, textureLookup));
                        break;
                    case "AnimateDecoration":
                    case "AnimateColor":
                    case "PulseColor":
                    case "ToggleBassClef":
                    case "ToggleStaveBackdrop":
                    case "ToggleLowNoteGuide":
                    case "ToggleHighNoteGuide":
                    case "ToggleKeyHints":
                    case "ToggleBeatPulse":
                    case "KeyChange":
                    case "SpellNote":
                    case "SetRhythm":
                    case "ManualPulse":
                    case "AnimateEffect":
                    case "PulseEffect":
                    case "SpawnParticles":
                    case "SpawnGradient":
                        data.Events.Add(new GameEvent { Data = evt });
                        break;
                    case "SpawnFreestyle":
                        float endT = evt.DespawnSec > evt.TimeSeconds
                            ? evt.DespawnSec
                            : chart.BeatsAfter(evt.TimeSeconds, evt.DurationBeats ?? 4.0) + evt.TimeSeconds;
                        chart.Freestyles.Add(new FreestyleSection
                        {
                            StartTime = evt.TimeSeconds,
                            EndTime = Math.Max(evt.TimeSeconds + 0.25f, endT),
                            TargetPoints = Math.Max(50, evt.TargetPoints ?? 400),
                            Style = string.IsNullOrWhiteSpace(evt.FreestyleStyle) ? "Auto" : evt.FreestyleStyle!
                        });
                        data.Events.Add(new GameEvent { Data = evt });
                        break;
                    default:
                        data.Warnings.Add($"Event {evt.SourceIndex}: unknown EventType '{evt.EventType}'");
                        break;
                }
                data.LastEventTime = Math.Max(data.LastEventTime, evt.TimeSeconds + evt.FadeInSec + evt.HoldSec + evt.FadeOutSec);
            }

            // Stable sort keeps the JSON order for events on the same beat.
            data.Events = data.Events.OrderBy(e => e.Data.TimeSeconds).ToList();
            return data;
        }

        static void ResolveTiming(LevelEvent evt, Chart chart)
        {
            if (evt.Bar.HasValue)
                evt.TimeSeconds = chart.BarBeatToSeconds(evt.Bar.Value, evt.Beat ?? 1.0);

            if (evt.TargetBar.HasValue)
                evt.TargetTimeSeconds = chart.BarBeatToSeconds(evt.TargetBar.Value, evt.TargetBeat ?? 1.0);

            double fi = evt.FadeInBeats ?? 0, ho = evt.HoldBeats ?? 0, fo = evt.FadeOutBeats ?? 0;
            if (fi > 0 || ho > 0 || fo > 0)
            {
                float t0 = evt.TimeSeconds;
                evt.FadeInSec = chart.BeatsAfter(t0, fi);
                evt.HoldSec = chart.BeatsAfter(t0, fi + ho) - evt.FadeInSec;
                evt.FadeOutSec = chart.BeatsAfter(t0, fi + ho + fo) - evt.FadeInSec - evt.HoldSec;
            }
            if (evt.DurationBeats is > 0)
                evt.Duration = chart.BeatsAfter(evt.TimeSeconds, evt.DurationBeats.Value);

            if (evt.LeaveBar.HasValue)
                evt.DespawnSec = chart.BarBeatToSeconds(evt.LeaveBar.Value, evt.LeaveBeat ?? 1.0);
        }

        // Stick to tempo mode virst, so that it is linked to the story mode, also would it be possible for the story mode to be able to track what things the player struggles with, and recommend them in the practice room?

        /// <summary>StaffStep is converted to a Y offset exactly as before (16px per step, -40 so it hovers above the note).</summary>
        public static float StaffStepToYOffset(int step) => step * 16f;

        static Decoration CreateDecoration(LevelEvent evt, Func<string?, Raylib_cs.Texture2D> textureLookup)
        {
            bool isText = evt.EventType == "SpawnText";
            float y = (evt.YOffset ?? 0f) + (evt.StaffStep.HasValue ? StaffStepToYOffset(evt.StaffStep.Value) : 0f);
            float x = evt.XOffset ?? 0f;
            float scale = evt.Scale ?? 1f, rot = evt.Rotation ?? 0f;
            var tint = Program.ResolveColor(evt.ColorHex, Raylib_cs.Color.White);

            return new Decoration
            {
                ID = string.IsNullOrWhiteSpace(evt.ID) ? Guid.NewGuid().ToString("N")[..8] : evt.ID!,
                SourceIndex = evt.SourceIndex,
                FollowStave = evt.FollowStave ?? false,
                IsStatic = evt.IsStatic ?? false,
                SpawnTime = evt.TimeSeconds,
                DespawnTime = evt.DespawnSec,
                FadeInSec = evt.FadeInSec,
                FadeOutSec = evt.FadeOutSec,
                Texture = isText ? default : textureLookup(evt.TextureName),
                IsText = isText,
                Text = (evt.Text ?? "").Replace("\\n", "\n"),
                FontSize = Math.Max(1, evt.FontSize ?? 30),
                OutlineThickness = Math.Max(0, evt.OutlineThickness ?? 0),
                ColorHex = evt.ColorHex, 
                OutlineColorHex = evt.OutlineColorHex,  
                OutlineColor = Program.ResolveColor(evt.OutlineColorHex, Raylib_cs.Color.Black), 
                IsBold = evt.IsBold ?? false,
                IsUnderlined = evt.IsUnderlined ?? false,
                IsAdditive = evt.IsAdditive ?? false,
                XOffset = x, YOffset = y, Scale = scale, Rotation = rot, Tint = tint,
                SpinSpeed = evt.SpinSpeed ?? 0f, BobSpeed = evt.BobSpeed ?? 0f, BobAmplitude = evt.BobAmplitude ?? 0f,
                StartXOffset = x, TargetXOffset = x, StartYOffset = y, TargetYOffset = y,
                StartScale = scale, TargetScale = scale, StartRot = rot, TargetRot = rot,
                StartColor = tint, TargetColor = tint,
            };
        }

        /// <summary>Reads just the song name/artist/genre for the level preview panel.</summary>
        public static LevelConfig? PeekConfig(string jsonPath)
        {
            if (!File.Exists(jsonPath)) return null;
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(jsonPath), null, LevelJson.Document) as JsonObject;
                if (node == null) return null;
                node.Remove("Events");
                return node.Deserialize<LevelConfig>(LevelJson.Read);
            }
            catch { return null; }
        }
    }
}