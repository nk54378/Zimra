using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Raylib_cs;

namespace RhythmGameUI
{
    partial class Program
    {
        // Guided rounds have no MIDI chart, backing arrangement, tempo or story rating.
        const int GuidedCount = 20;
        const string GuidedKeyId = "guided_keys";
        const string GuidedLandmarkId = "guided_landmarks";

        /// <summary>
        /// Untimed, one-note-at-a-time versions of the note-reading drills. They live in the same category as the
        /// scrolling drill they teach (listed just above it), rather than in a separate "Guided" tab.
        /// </summary>
        static readonly (PracticeSkill Skill, string PairedWith)[] GuidedSkillPairs =
        {
            (GuidedSkill(GuidedLandmarkId, "Treble Landmarks (Guided)", 60, 74,
                "Learn middle C, treble G and high C first, then find their neighbours from them.", PracticeCategory.Notes), "treble_landmarks"),
            (GuidedSkill("guided_treble", "Treble Full Stave (Guided)", 64, 77,
                "Read all five lines and four spaces, starting with E4 on the bottom line.", PracticeCategory.Notes), "treble_full"),
            (GuidedSkill("guided_high", "Upper Ledger Lines (Guided)", 79, 88,
                "Read from the space above treble F5 up to the third ledger line, E6.", PracticeCategory.Notes), "treble_ledger"),
            (GuidedSkill("guided_low", "Lower Ledger Lines (Guided)", 53, 62,
                "Read down from the space below treble E4, through middle C to F3.", PracticeCategory.Notes), "treble_ledger"),
            (GuidedSkill("guided_bass", "Bass Clef Basics (Guided)", 43, 57,
                "Find F3 between the clef dots, then use it to read nearby lines and spaces.", PracticeCategory.Notes, true), "bass_basics"),
            (GuidedSkill(GuidedKeyId, "Key Signatures (Guided)", 63, 78,
                "Read treble notes in G, F, D and Bb major. The signature changes every five notes.", PracticeCategory.Notes), "accidentals"),
        };
        static readonly PracticeSkill[] GuidedSkills = GuidedSkillPairs.Select(p => p.Skill).ToArray();

        /// <summary>Every drill in menu order: each guided round sits just before the scrolling drill it pairs with.
        /// Built on first use, since PracticeSkills lives in another file and static initialisers across partial
        /// class files have no guaranteed order.</summary>
        static PracticeSkill[]? menuSkills;
        static PracticeSkill[] MenuSkills => menuSkills ??= PracticeSkills
            .SelectMany(s => GuidedSkillPairs.Where(g => g.PairedWith == s.Id).Select(g => g.Skill).Append(s))
            .Concat(GuidedSkillPairs.Where(g => PracticeSkills.All(s => s.Id != g.PairedWith)).Select(g => g.Skill))
            .ToArray();

        static bool IsGuided(PracticeSkill s) => s.Pattern == PracticePattern.GuidedReading;

        static PracticeSkill GuidedSkill(string id, string name, int low, int high, string text, PracticeCategory category, bool bass = false) =>
            new PracticeSkill
            {
                Id = id, Name = name, Category = category, Description = text,
                Pattern = PracticePattern.GuidedReading,
                HandMode = bass ? PracticeHandMode.BassOnly : PracticeHandMode.TrebleOnly,
                MinPitch = low, MaxPitch = high, AllowedSteps = Array.Empty<int>(),
                AllowedKeySigs = id == GuidedKeyId ? new[] { 1, -1, 2, -2 } : new[] { 0 }
            };

        const string GuidedBestFile = "guided_bests.json";
        static Dictionary<string, int> guidedBests = new();
        static bool guidedBestsLoaded;
        static void LoadGuidedBestsOnce()
        {
            if (guidedBestsLoaded) return;
            guidedBestsLoaded = true;
            try
            {
                string file = SavePath(GuidedBestFile);
                if (File.Exists(file))
                    guidedBests = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(file)) ?? new();
            }
            catch (Exception e) { Console.WriteLine("[Guided] Scores unavailable: " + e.Message); }
        }

        static GuidedRound? guidedRound;

        static void DrawGuidedSetup(PracticeSkill skill, Rectangle panel)
        {
            float scale = Math.Min(1f, Math.Min(panel.Height / 525f, panel.Width / 490f));
            float x = panel.X + 30f * scale, y = panel.Y + 26f * scale;
            float width = panel.Width - 60f * scale;
            Ui.Text("GUIDED   /   ONE NOTE AT A TIME", x, y, 22f * scale, Theme.Perfect, Ui.Body);
            Ui.Text(Ui.Fit(skill.Name, width, 38f * scale), x, y + 40f * scale, 38f * scale, Theme.Text);
            y += 104f * scale;
            foreach (var line in Wrap(skill.Description, width, 23f * scale, Ui.Body))
            {
                Ui.Text(line, x, y, 23f * scale, Theme.TextDim, Ui.Body);
                y += 28f * scale;
            }
            y += 26f * scale;
            Ui.Text($"{GuidedCount} notes   /   No time limit", x, y, 25f * scale, Theme.Text, Ui.Body);
            Ui.Text("MIDI, laptop keys or on-screen piano", x, y + 40f * scale, 22f * scale, Theme.TextDim, Ui.Body);
            string best = guidedBests.TryGetValue(skill.Id, out int points)
                ? $"Personal best   {points:N0} / {GuidedCount * 1000:N0}" : "First round";
            Ui.Text(best, x, y + 104f * scale, 24f * scale, Theme.Gold, Ui.Body);
            var start = new Rectangle(x, panel.Y + panel.Height - 88f * scale, width, 62f * scale);
            if (Ui.Button(start, "START DRILL", !isTransitioning, 30f * scale, "guided_start") ||
                (!isTransitioning && Raylib.IsKeyPressed(KeyboardKey.Enter)))
            {
                BeginTransition(() =>
                {
                    guidedRound = new GuidedRound(skill);
                    SetState(GameState.GuidedPractice);
                });
            }
        }

        static void DrawGuidedPractice(float dt)
        {
            Ui.BeatPulse = 0f;
            DrawMenuBackdrop(dt, "bg_auvora");
            if (guidedRound == null) { SetState(GameState.PracticeRoom); return; }
            guidedRound.Frame();
        }

        sealed class GuidedRound
        {
            enum Stage { Lesson, Reading, Paused, Results }
            readonly PracticeSkill skill;
            readonly bool bass;
            readonly bool keys;
            readonly record struct Prompt(int Pitch, int Step, int Key, string Name);
            readonly List<Prompt> deck = new(GuidedCount);
            readonly HashSet<int> midiHeld = new();
            readonly Dictionary<string, int> errors = new();
            readonly Prompt[] examples;
            Stage stage = Stage.Lesson;
            int index, wrong, missesHere, streak, longest, firstTry, hints, points;
            bool hint, newBest, saveFailed;
            double startTime, elapsed, pausedAt, advanceAt;
            int lastWrong = -1;
            double wrongUntil;
            string feedback = "";
            float scale, left, top;
            bool Accepting => !isTransitioning && Raylib.IsWindowFocused();

            public GuidedRound(PracticeSkill selected)
            {
                skill = selected;
                bass = skill.HandMode == PracticeHandMode.BassOnly;
                keys = skill.Id == GuidedKeyId;
                if (!hasGuidedSound)
                {
                    try
                    {
                        guidedKeySound = CreateMetronomeSound(261.62557f, 0.43f, 0.36f, pitched: true);
                        hasGuidedSound = true;
                    }
                    catch (Exception ex) { Console.WriteLine("[Guided] Key feedback unavailable: " + ex.Message); }
                }
                // Derive pitch and spelling from the same written letter. Accidentals never
                // change its vertical position, including F# on both F lines/spaces.
                bool landmarks = skill.Id == GuidedLandmarkId;
                examples = keys
                    ? new[] { Written(65, 1), Written(67, 1), Written(77, 1) }
                    : landmarks ? new[] { Written(60, 0), Written(67, 0), Written(72, 0) }
                    : Enumerable.Range(skill.MinPitch, skill.MaxPitch - skill.MinPitch + 1)
                        .Where(n => n % 12 is 0 or 2 or 4 or 5 or 7 or 9 or 11)
                        .Select(n => Written(n, 0)).ToArray();
                if (keys)
                {
                    // Cover every altered letter in each group, with natural distractors.
                    foreach (int key in skill.AllowedKeySigs)
                    {
                        int[] changed = key switch
                        {
                            1 => new[] { 65, 77 },
                            -1 => new[] { 71 },
                            2 => new[] { 72, practiceRng.Next(2) == 0 ? 65 : 77 },
                            _ => new[] { 71, practiceRng.Next(2) == 0 ? 64 : 76 }
                        };
                        var group = changed.Select(n => Written(n, key)).ToList();
                        var natural = new[] { 64, 65, 67, 69, 71, 72, 74, 76, 77 }
                            .Select(n => Written(n, key)).Where(n => n.Pitch % 12 is 0 or 2 or 4 or 5 or 7 or 9 or 11).ToList();
                        Shuffle(natural);
                        group.AddRange(natural.Take(5 - group.Count));
                        AddGroup(group);
                    }
                }
                else if (landmarks)
                {
                    // Each group: the three landmarks plus two neighbours read from them
                    int[] near = { 62, 64, 65, 69, 71, 74 };
                    while (deck.Count < GuidedCount)
                    {
                        var group = examples.ToList();
                        var extra = near.Select(n => Written(n, 0)).ToList();
                        Shuffle(extra);
                        group.AddRange(extra.Take(2));
                        AddGroup(group);
                    }
                }
                else
                {
                    while (deck.Count < GuidedCount) AddGroup(examples.ToList());
                }
            }

            Prompt Written(int natural, int signature)
            {
                int letter = (natural % 12) switch
                {
                    0 => 0, 2 => 1, 4 => 2, 5 => 3, 7 => 4, 9 => 5, 11 => 6,
                    _ => throw new ArgumentException("Expected a natural note.")
                };
                int alter = StaffMath.KeySigAccs(signature)[letter];
                int pitch = natural + alter;
                var steps = StaffMath.StepsFromSpelling(pitch, letter, alter);
                string suffix = alter < 0 ? "b" : alter > 0 ? "#" : "";
                char name = "CDEFGAB"[letter];
                return new Prompt(pitch, bass ? steps.bass : steps.treble, signature,
                    $"{name}{suffix}{natural / 12 - 1}");
            }

            static void Shuffle(List<Prompt> group)
            {
                for (int i = group.Count - 1; i > 0; i--)
                {
                    int j = practiceRng.Next(i + 1);
                    (group[i], group[j]) = (group[j], group[i]);
                }
            }

            void AddGroup(List<Prompt> group)
            {
                Shuffle(group);
                if (deck.Count > 0 && deck[^1].Pitch == group[0].Pitch)
                    (group[0], group[1]) = (group[1], group[0]);
                deck.AddRange(group.Take(GuidedCount - deck.Count));
            }

            void Finish()
            {
                stage = Stage.Results;
                newBest = !guidedBests.TryGetValue(skill.Id, out int previous) || points > previous;
                if (!newBest) return;
                guidedBests[skill.Id] = points;
                try { WriteFileAtomic(SavePath(GuidedBestFile), JsonSerializer.Serialize(guidedBests)); }
                catch (Exception ex)
                {
                    saveFailed = true;
                    Console.WriteLine("[Guided] Could not save score: " + ex.Message);
                }
            }

            void Strike(int pitch, bool multiple, double now)
            {
                var question = deck[index];
                if (multiple || pitch != question.Pitch)
                {
                    wrong++;
                    lastWrong = pitch;
                    wrongUntil = now + 0.42;
                    missesHere++;
                    streak = 0;
                    string error = keys ? $"{question.Name} in {StaffMath.KeyName(question.Key, false)}" : question.Name;
                    errors[error] = errors.GetValueOrDefault(error) + 1;
                    feedback = multiple ? "Play one note at a time."
                        : pitch % 12 == question.Pitch % 12
                            ? $"Right letter. Try {(pitch < question.Pitch ? "a higher" : "a lower")} octave."
                            : keys && Math.Abs(pitch - question.Pitch) == 1
                                ? "Check the sharps or flats beside the clef."
                                : $"You played {PitchLabel(pitch)}. Try again.";
                    return;
                }

                double seconds = Math.Max(0, now - startTime);
                elapsed += seconds;
                bool clean = missesHere == 0 && !hint;
                if (clean) firstTry++;
                streak = clean ? streak + 1 : 0;
                longest = Math.Max(longest, streak);
                // Accuracy dominates. Only unassisted first tries qualify for a speed bonus.
                int bonus = (int)Math.Round(300 * Math.Clamp((5.0 - seconds) / 4.25, 0.0, 1.0));
                int earned = clean ? 700 + bonus : hint ? 100 : Math.Max(150, 500 - 100 * (missesHere - 1));
                points += earned;
                feedback = $"{question.Name}    +{earned}";
                advanceAt = now + 0.22;
            }

            // Only echo laptop and mouse input so a connected piano is not doubled.
            static void SoundKey(int pitch)
            {
                if (!hasGuidedSound) return;
                Raylib.SetSoundPitch(guidedKeySound, MathF.Pow(2f, (pitch - 60) / 12f));
                Raylib.PlaySound(guidedKeySound);
            }

            // Drain during the intro, pause and success flash to prevent stale input.
            int PollInput(bool listen, out bool multiple)
            {
                int pitch = -1;
                bool chord = false;
                void Take(int note)
                {
                    if (pitch >= 0 && note != pitch) chord = true;
                    pitch = note;
                }
                while (MidiInput.Queue.TryDequeue(out var ev))
                {
                    if (!ev.pressed) midiHeld.Remove(ev.pitch);
                    else if (midiHeld.Add(ev.pitch) && listen) Take(ev.pitch);
                }
                if (listen)
                {
                    int shift = LaptopOctaveOffset();
                    foreach (var (key, note) in LaptopKeys)
                        if (Raylib.IsKeyPressed(key))
                        {
                            SoundKey(note + shift);
                            Take(note + shift);
                        }
                }
                multiple = chord;
                return pitch;
            }

            void Leave()
            {
                BeginTransition(() =>
                {
                    guidedRound = null;
                    SetState(GameState.PracticeRoom);
                });
            }

            public void Frame()
            {
                scale = Math.Min(screenWidth / 1440f, screenHeight / 900f);
                left = (screenWidth - 1440 * scale) / 2f;
                top = (screenHeight - 900 * scale) / 2f;
                double now = Raylib.GetTime();
                bool enter = Accepting && Raylib.IsKeyPressed(KeyboardKey.Enter);
                if (BackPressed()) Leave();
                bool wasPaused = stage == Stage.Paused;
                if (stage == Stage.Reading && !isTransitioning &&
                    (!Raylib.IsWindowFocused() || Raylib.IsKeyPressed(KeyboardKey.Tab)))
                {
                    stage = Stage.Paused;
                    pausedAt = now;
                }
                // Start the clock on the first visible frame of the target.
                bool revealing = stage == Stage.Reading && startTime < 0;
                if (revealing) startTime = now;
                bool listen = !revealing && stage == Stage.Reading && advanceAt == 0 && Accepting;
                int note = PollInput(listen, out bool multiple);
                if (stage == Stage.Reading && advanceAt != 0 && now >= advanceAt)
                {
                    index++;
                    advanceAt = 0;
                    feedback = "";
                    lastWrong = -1;
                    wrongUntil = 0;
                    missesHere = 0;
                    hint = false;
                    startTime = now;
                    if (index == deck.Count) Finish();
                }

                Text("GUIDED PRACTICE", 104, 43, 22, Theme.Perfect);
                Text(skill.Name, 100, 75, 46, Theme.Text, title: true);
                if (Button("Drills", 1140, 58, 194, 58)) Leave();
                Ui.Panel(Box(100, 155, 1240, 662), 0.065f, 3 * scale);
                if (stage == Stage.Lesson)
                {
                    Lesson();
                    if (Button("OK", 555, 717, 330, 68) || enter)
                    {
                        stage = Stage.Reading;
                        startTime = -1;
                    }
                }
                else if (stage == Stage.Paused)
                {
                    Centre("Paused", 720, 335, 52, Theme.Text, true);
                    Centre("Your time is on hold.", 720, 415, 28, Theme.TextDim);
                    bool resume = Button("Resume", 550, 545, 340, 70);
                    if (wasPaused && (resume || enter || (Accepting && Raylib.IsKeyPressed(KeyboardKey.Tab))))
                    {
                        if (startTime >= 0) startTime += now - pausedAt;
                        if (advanceAt != 0) advanceAt += now - pausedAt;
                        stage = Stage.Reading;
                    }
                }
                else if (stage == Stage.Results)
                {
                    Results();
                    if (Button("Try again", 545, 713, 350, 70) || enter)
                        guidedRound = new GuidedRound(skill);
                }
                else
                {
                    if (listen && Raylib.IsKeyPressed(KeyboardKey.Space)) ShowHint();
                    if (listen && note >= 0 && !isTransitioning) Strike(note, multiple, now);
                    Reading(now, listen && note < 0);
                }
                string controls = stage switch
                {
                    Stage.Lesson => "Enter start    /    Esc drills",
                    Stage.Reading => "Space hint    /    Tab pause    /    Esc drills",
                    Stage.Paused => "Enter resume    /    Esc drills",
                    _ => "Enter retry    /    Esc drills"
                };
                Text(Ui.Fit(MidiInput.Status, 580 * scale, 21 * scale, Ui.Body), 105, 850, 21, Theme.TextDim);
                Ui.TextRight(controls, X(1335), Y(850), 21 * scale, Theme.TextDim, Ui.Body);
            }

            void ShowHint()
            {
                if (hint) return;
                hints++;
                hint = true;
            }

            float X(float x) => left + x * scale;
            float Y(float y) => top + y * scale;
            Rectangle Box(float x, float y, float w, float h) => new(X(x), Y(y), w * scale, h * scale);
            void Text(string text, float x, float y, float size, Color color, bool title = false) =>
                Ui.Text(text, X(x), Y(y), size * scale, color, title ? Ui.Display : Ui.Body);
            void Centre(string text, float x, float y, float size, Color color, bool title = false)
            {
                var font = title ? Ui.Display : Ui.Body;
                float px = size * scale;
                if (x == 720f && text.Length > 40)
                    px *= Math.Min(1f, 1130f * scale / Math.Max(1f, Ui.Measure(text, px, font).X));
                Ui.TextCentered(text, X(x), Y(y), px, color, font);
            }
            bool Button(string text, float x, float y, float width, float height) =>
                Ui.Button(Box(x, y, width, height), text, Accepting, 27 * scale, "guided_" + text);
            void Line(float x, float y, float x2, float y2, float width, Color color) =>
                Raylib.DrawLineEx(new Vector2(X(x), Y(y)), new Vector2(X(x2), Y(y2)), width * scale, color);

            void Lesson()
            {
                var (first, second) = skill.Id switch
                {
                    "guided_bass" => ("Count from the bottom. D3 is on line 3. F3 is on line 4, between the dots.",
                        "The lines read G B D F A. The spaces read A C E G."),
                    "guided_treble" => ("Count from the bottom. E4 is on line 1. The treble clef curls around G4 on line 2.",
                        "The lines read E G B D F. The spaces spell F A C E."),
                    "guided_high" => ("Start at F5 on the top line. The space above it is G5.",
                        "Count upwards. The three short lines are A5, C6 and E6."),
                    "guided_low" => ("Start at E4 on the bottom line. The space below it is D4.",
                        "Count downwards. The short lines are middle C (C4), A3 and F3."),
                    GuidedLandmarkId => ("Middle C sits on its own short line below the stave. Treble G is line 2, where the clef curls.",
                        "High C is in the third space. Every other note is a step or skip from one of these three."),
                    _ => ("Read the signs after the clef. A sharp raises a note by one semitone. A flat lowers it.",
                        "They apply in every octave. Here both Fs become F#, while G stays natural.")
                };
                Centre(first, 720, 194, 26, Theme.Text);
                Centre(second, 720, 236, 25, Theme.TextDim);
                float baseY = Staff(410, 17, keys ? 1 : 0);
                if (!keys)
                    for (int row = 0; row < 5; row++)
                        Centre((5 - row).ToString(), 1270, baseY + row * 34 - 11, 22, Theme.TextDim);
                for (int i = 0; i < examples.Length; i++)
                {
                    var ex = examples[i];
                    float x = 405 + 755f * i / (examples.Length - 1);
                    Color col = keys ? (ex.Name.Contains('#') ? Theme.Gold : Theme.Text)
                        : ex.Step % 2 == 0 ? Theme.Perfect : Theme.Text;
                    Head(x, baseY, 17, ex.Step, col);
                    Centre(ex.Name, x, 551, 26, col);
                }
                Centre(keys ? "G: F#      /      F: Bb      /      D: F# C#      /      Bb: Bb Eb"
                    : skill.Id == GuidedLandmarkId ? "Landmarks: middle C (C4), treble G (G4) and high C (C5)."
                    : "Blue notes sit on lines. White notes sit in spaces.", 720, 602, 24, Theme.Perfect);
                Centre($"Play {GuidedCount} notes, one at a time. Each stays until you play the right pitch and octave.",
                    720, 645, 24, Theme.Text);
                Centre("First tries score most. Faster answers earn a bonus. Hints reduce the points for that note.",
                    720, 679, 21, Theme.TextDim);
            }

            // Steps are half a line apart and increase downwards from the top line.
            float Staff(float centre, float gap, int signature)
            {
                float topY = centre - gap * (skill.Id == "guided_high" ? 1 : skill.Id == "guided_low" ? 7 : skill.Id == GuidedLandmarkId ? 5 : 4);
                Color lines = Theme.WithAlpha(Theme.Text, 0.76f);
                for (int row = 0; row < 5; row++)
                {
                    float y = topY + 2 * gap * row;
                    Line(200, y, 1240, y, 2.2f, lines);
                }
                var clef = bass ? texBassClef : texTrebleClef;
                if (clef.Id != 0)
                    Ui.TextureCentered(clef, X(270), Y(topY + (bass ? 3 : 4) * gap),
                        ClefScale * gap / StepSpacing * scale, Color.White);
                else Centre(bass ? "Bass" : "Treble", 268, topY + 4 * gap - 15, 26, Theme.Perfect);
                for (int i = 0; i < Math.Abs(signature); i++)
                {
                    bool sharp = signature > 0;
                    int step = (sharp ? StaffMath.SharpSigSteps : StaffMath.FlatSigSteps)[i];
                    float x = 357 + i * 30, y = topY + gap * step;
                    var tex = sharp ? texSharp : texFlat;
                    if (tex.Id != 0)
                        Ui.TextureCentered(tex, X(x), Y(y), AccScale * gap / StepSpacing * scale, Theme.Gold);
                    else Centre(sharp ? "#" : "b", x, y - 20, 40, Theme.Gold);
                }
                return topY;
            }

            void Head(float x, float topY, float gap, int step, Color color)
            {
                for (int line = -2; line >= step; line -= 2)
                    Line(x - gap * 1.85f, topY + line * gap, x + gap * 1.85f, topY + line * gap, 3, Theme.Text);
                for (int line = 10; line <= step; line += 2)
                    Line(x - gap * 1.85f, topY + line * gap, x + gap * 1.85f, topY + line * gap, 3, Theme.Text);
                float y = topY + step * gap;
                if (texHeadCrotchet.Id != 0)
                    Ui.TextureCentered(texHeadCrotchet, X(x), Y(y), NoteScale * gap / StepSpacing * scale, color);
                else Raylib.DrawEllipse((int)X(x), (int)Y(y), 1.26f * gap * scale, gap * scale, color);
            }

            void Reading(double now, bool allowClick)
            {
                Prompt q = deck[index];
                bool hit = advanceAt != 0;
                Text($"Note {index + 1} / {deck.Count}", 158, 191, 27, Theme.Text);
                Centre($"{points:N0} points", 720, 190, 29, Theme.Gold);
                Ui.TextRight($"Streak {streak}", X(1282), Y(191), 27 * scale, Theme.Text, Ui.Body);
                Raylib.DrawRectangleRec(Box(158, 237, 1124, 6), Theme.Background);
                int done = index + (hit ? 1 : 0);
                if (done > 0) Raylib.DrawRectangleRec(Box(158, 237, 1124f * done / deck.Count, 6), Theme.Perfect);
                if (keys)
                    Text($"Signature {1 + index / 5} of 4", 158, 267, 22, Theme.TextDim);
                float y = Staff(411, 18, q.Key);
                Head(720, y, 18, q.Step, hit ? Theme.Good : Theme.Perfect);
                if (hint && !hit && now >= wrongUntil)
                    Centre($"Play {q.Name}   /   {LaptopHint(q.Pitch)}", 720, 558, 26, Theme.Gold);
                else
                    Centre(feedback.Length == 0 ? "Play the note" : feedback, 720, 558, 27,
                        hit ? Theme.Good : missesHere > 0 ? Theme.Okay : Theme.TextDim);
                if (!hint && !hit && Button("Hint", 1115, 540, 165, 52) && allowClick)
                    ShowHint();

                // A real clickable keyboard also covers notes outside small MIDI controllers.
                int clicked = Piano(q, allowClick, now);
                if (clicked >= 0)
                {
                    SoundKey(clicked);
                    Strike(clicked, false, now);
                }
                Centre("Click a key or play on MIDI. Laptop: Z = C3, Q = C4. Hold Down or Up to shift one octave.",
                    720, 762, 21, Theme.TextDim);
            }

            static string LaptopHint(int pitch)
            {
                foreach (int shift in new[] { 0, -12, 12 })
                    foreach (var (key, p) in LaptopKeys)
                        if (pitch == p + shift)
                        {
                            string label = key switch
                            {
                                KeyboardKey.LeftBracket => "[", KeyboardKey.Comma => ",",
                                KeyboardKey.Period => ".", KeyboardKey.Slash => "/",
                                KeyboardKey.Semicolon => ";", KeyboardKey.Two => "2",
                                KeyboardKey.Three => "3", KeyboardKey.Five => "5",
                                KeyboardKey.Six => "6", KeyboardKey.Seven => "7",
                                KeyboardKey.Nine => "9", KeyboardKey.Zero => "0",
                                _ => key.ToString()
                            };
                            return "Laptop: " + (shift == 0 ? "" : shift < 0 ? "Down + " : "Up + ") + label;
                        }
                return "Use the highlighted key";
            }

            int Piano(Prompt q, bool allowClick, double now)
            {
                int start = bass ? 36 : skill.Id == "guided_high" ? 72 : skill.Id == "guided_low" ? 48 : 60;
                const float width = 70f, x0 = 195f;
                int hovered = -1;
                // Hit-test first so the white key underneath a black key never lights up too.
                for (int pass = 0; pass < 2; pass++)
                for (int layer = 0; layer < 2; layer++)
                {
                    int whites = 0;
                    for (int pitch = start; pitch <= start + 24; pitch++)
                    {
                        int pc = pitch % 12;
                        bool black = pc is 1 or 3 or 6 or 8 or 10;
                        float x = x0 + width * whites;
                        if (!black) whites++;
                        if (black != (layer == 1)) continue;
                        Rectangle r = black ? Box(x - 21, 614, 40, 79) : Box(x, 614, width - 2, 124);
                        if (pass == 0)
                        {
                            if (Ui.MouseOver(black ? r : Box(x, 614, width, 124))) hovered = pitch;
                            continue;
                        }
                        bool hover = hovered == pitch;
                        Color fill = (hint || advanceAt != 0) && pitch == q.Pitch
                            ? advanceAt != 0 ? Theme.Good : Theme.Gold
                            : pitch == lastWrong && now < wrongUntil ? Theme.Miss
                            : hover && allowClick ? Theme.Perfect : black ? Theme.Background : Theme.Text;
                        Raylib.DrawRectangleRounded(r, 0.10f, 5, fill);
                        if (pc == 0) Centre(PitchLabel(pitch), x + 34, 704, 20, Theme.Background);
                    }
                }
                return allowClick && Raylib.IsMouseButtonPressed(MouseButton.Left) ? hovered : -1;
            }

            void Results()
            {
                Centre("ROUND COMPLETE", 720, 216, 31, Theme.Perfect, true);
                Centre($"{points:N0} / {deck.Count * 1000:N0}", 720, 280, 65, Theme.Text, true);
                Centre(saveFailed ? "Score could not be saved" : newBest ? "New personal best" :
                    $"Personal best   {guidedBests[skill.Id]:N0}", 720, 366, 27, Theme.Gold);
                Line(200, 429, 1240, 429, 2, Theme.TextFaint);
                void Stat(float x, string title, string value)
                {
                    Centre(title, x, 468, 23, Theme.TextDim);
                    Centre(value, x, 509, 36, Theme.Text);
                }
                Stat(323, "Accuracy", $"{100.0 * deck.Count / (deck.Count + wrong):0.0}%");
                Stat(584, "First try, no hint", $"{firstTry} / {deck.Count}");
                Stat(852, "Average time", $"{elapsed / deck.Count:0.00} s");
                Stat(1117, "Best streak", longest.ToString());
                Centre($"Wrong attempts: {wrong}      /      Hints: {hints}", 720, 595, 25, Theme.TextDim);
                string review = string.Join("     ", errors.OrderByDescending(pair => pair.Value)
                    .Take(3).Select(pair => $"{pair.Key} ({pair.Value})"));
                Centre(review.Length > 0 ? "Review: " + review : "No wrong attempts", 720, 646, 25,
                    review.Length > 0 ? Theme.Okay : Theme.Good);
            }
        }
    }
}
