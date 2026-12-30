using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;
using Raylib_cs;

namespace RhythmGameUI
{
    /// <summary>Main entry point, menus, audio and screen flow. Gameplay lives in Gameplay.cs.</summary>
    partial class Program
    {
        // ---------------- Window & flow ----------------
        static int screenWidth, screenHeight;
        static GameState currentState = GameState.MainMenu;
        static GameState stateBeforeRoster = GameState.MainMenu;
        static bool quitRequested;
        static float stateTime;                 // seconds since the current screen opened

        // ---------------- Worlds ----------------
        class WorldInfo
        {
            public string Name = "", Theme = "", Description = "", BackgroundImage = "";
            public Vector2[] Map = Array.Empty<Vector2>();
        }

        static readonly WorldInfo[] worlds =
        {
            new() {
                Name = "Auvora", Theme = "EDM Classical", BackgroundImage = "bg_auvora",
                Description = "When Tehilo was forced to flee Zimra,\nhe came across this quiet, dreamy planet.",
                Map = new Vector2[] { new(0.10f, 0.10f), new(0.25f, 0.40f), new(0.50f, 0.20f), new(0.75f, 0.20f), new(0.60f, 0.50f),
                                      new(0.35f, 0.65f), new(0.10f, 0.80f), new(0.25f, 0.95f), new(0.65f, 0.90f), new(0.85f, 0.55f) }
            },
            new() {
                Name = "Dubrath", Theme = "Dubstep / Bass House", BackgroundImage = "bg_dubrath",
                Description = "A volcanic planet with eruptions\ntimed to bass drops.",
                Map = new Vector2[] { new(0.80f, 0.90f), new(0.50f, 0.80f), new(0.20f, 0.90f), new(0.20f, 0.60f), new(0.50f, 0.50f),
                                      new(0.80f, 0.60f), new(0.80f, 0.30f), new(0.50f, 0.20f), new(0.20f, 0.30f), new(0.50f, 0.05f) }
            },
            new() {
                Name = "Mbelumi", Theme = "Gospel / Jazz / Afro", BackgroundImage = "bg_mbelumi",
                Description = "Originally a tropical rhythmic environment, but was\nforced to adopt chord structures to survive.",
                Map = new Vector2[] { new(0.10f, 0.10f), new(0.10f, 0.50f), new(0.20f, 0.90f), new(0.50f, 0.95f), new(0.80f, 0.90f),
                                      new(0.90f, 0.50f), new(0.80f, 0.20f), new(0.50f, 0.15f), new(0.35f, 0.40f), new(0.50f, 0.60f) }
            },
        };
        static int selectedWorld = 1;
        static float worldSlide;                // animates the world card when switching

        // ---------------- Level preview ----------------
        static string selectedLevelPath = "";
        static int selectedLevelIndex = -1;
        static LevelConfig? previewConfig;
        static float previewSlide;

        // ---------------- Level preview & Difficulty ----------------
        enum Difficulty { Ripple, Pulse, Surge, Shockwave }
        static Difficulty selectedDifficulty = Difficulty.Pulse;

        static readonly (Difficulty diff, string title, string sub, string[] suffixes)[] DifficultyDefs =
        {
            (Difficulty.Ripple,    "RIPPLE",    "(Easy)",   new[] { "_ripple", "_easy" }),
            (Difficulty.Pulse,     "PULSE",     "(Normal)", new[] { "_pulse", "_normal", "" }), // "" lets existing level*.mid work as Pulse
            (Difficulty.Surge,     "SURGE",     "(Hard)",   new[] { "_surge", "_hard" }),
            (Difficulty.Shockwave, "SHOCKWAVE", "(Expert)", new[] { "_shockwave", "_expert" }),
        };

        static Color DifficultyColor(Difficulty d) => d switch
        {
            Difficulty.Ripple    => Theme.Perfect, // Cyan
            Difficulty.Pulse     => Theme.Good,    // Green
            Difficulty.Surge     => Theme.Okay,    // Orange
            Difficulty.Shockwave => Theme.Accent,  // Red
            _ => Theme.Text
        };

        /// <summary>Finds the MIDI path for a specific difficulty, or null if that difficulty hasn't been charted yet.</summary>
        static string? GetDifficultyPath(int world, int index, Difficulty diff)
        {
            var def = DifficultyDefs[(int)diff];
            foreach (var suffix in def.suffixes)
            {
                string path = $"Levels/World{world}/level{index + 1}{suffix}.mid";
                if (FileExistsCached(path)) return path;
            }
            return null;
        }

        // The level select asks "does this MIDI / cutscene exist?" for every node and difficulty, every frame. Hitting
        // the disk that often made the menus hitch, so answers are remembered for a couple of seconds (short enough
        // that a newly added level still appears almost immediately).
        static readonly Dictionary<string, (bool exists, double checkedAt)> fileExistsCache = new();
        public static bool FileExistsCached(string path)
        {
            double now = Raylib.IsWindowReady() ? Raylib.GetTime() : 0;
            if (fileExistsCache.TryGetValue(path, out var e) && now - e.checkedAt < 2.0 && now >= e.checkedAt)
                return e.exists;
            bool exists = File.Exists(path);
            if (fileExistsCache.Count > 4096) fileExistsCache.Clear();
            fileExistsCache[path] = (exists, now);
            return exists;
        }

        /// <summary>True if at least one difficulty MIDI exists for this level node.</summary>
        static bool AnyDifficultyExists(int world, int index) =>
            DifficultyDefs.Any(d => GetDifficultyPath(world, index, d.diff) != null);

        /// <summary>Strips _ripple, _easy, _pulse, etc. so all difficulties share levelX.json and levelX.mp3.</summary>
        public static string GetBaseLevelPath(string midiPath)
        {
            string dir = Path.GetDirectoryName(midiPath) ?? "";
            string name = Path.GetFileNameWithoutExtension(midiPath);
            string ext = Path.GetExtension(midiPath);

            foreach (var d in DifficultyDefs)
                foreach (var s in d.suffixes)
                    if (!string.IsNullOrEmpty(s) && name.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                        return Path.Combine(dir, name[..^s.Length] + ext).Replace('\\', '/');

            return midiPath;
        }

        /// <summary>Returns 0 (Ripple), 1 (Pulse), 2 (Surge), or 3 (Shockwave) for a MIDI path.</summary>
        public static int GetDifficultyIndex(string midiPath)
        {
            if (string.IsNullOrEmpty(midiPath)) return (int)selectedDifficulty;
            string name = Path.GetFileNameWithoutExtension(midiPath);
            foreach (var (diff, _, _, suffixes) in DifficultyDefs)
            {
                foreach (var s in suffixes)
                {
                    if (!string.IsNullOrEmpty(s) && name.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                        return (int)diff;
                }
            }
            return (int)Difficulty.Pulse; // Plain levelX.mid is Pulse (Normal)
        }

        // ---------------- Banter preview ----------------
        static bool banterPlaying;
        static int banterLineIndex;
        static float banterLineTimer;
        static float banterTransition;          // 0 = level PreviewImage scene, 1 = character banter

        static (string Speaker, string Text)[] GetBanterLines()
        {
            if (previewConfig?.Banter == null || previewConfig.Banter.Length == 0)
                return Array.Empty<(string, string)>();

            var result = new List<(string Speaker, string Text)>();
            foreach (var raw in previewConfig.Banter)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                int colon = raw.IndexOf(':');
                if (colon > 0)
                {
                    string speaker = raw[..colon].Trim();
                    string text = CleanText(raw[(colon + 1)..].Trim());
                    result.Add((speaker, text));
                }
                else
                {
                    result.Add(("", CleanText(raw.Trim())));
                }
            }
            return result.ToArray();
        }

        // ---------------- Shared assets ----------------
        static readonly LevelEditor editor = new();
        static readonly Dictionary<string, Texture2D> textureCache = new(StringComparer.OrdinalIgnoreCase);
        static readonly TriangleField triangles = new();

        static Texture2D texHeadCrotchet, texHeadMinim, texHeadSemibreve, texFlagQuaver;
        static Texture2D texRestWhole, texRestHalf, texRestQuarter, texRestEighth, texRestSixteenth;
        static Texture2D texTrebleClef, texBassClef, texArrow, texSharp, texFlat, texNatural, texEnemy;

        public static Sound sfxButtonRegular;
        public static Sound sfxButtonTransition;

        // ---------------- Audio ----------------
        const float MenuBpm = 128f;             // This is the tempo for BEWM by Slushii x Tokyo Machine
        static Music menuMusic;
        static bool hasMenuMusic;

        // ---------------- Transitions ----------------
        static bool isTransitioning;
        static float transitionProgress;
        static Action? pendingTransitionAction;
        static bool skipNextDt;

        // ---------------- Scores ----------------
        class BestScore { public int Score { get; set; } public float Accuracy { get; set; } public string Rank { get; set; } = "F"; public int MaxCombo { get; set; } }
        static Dictionary<string, BestScore> bestScores = new();
        const string ScoresFile = "scores.json";

        // =====================================================================
        /// Set when the Assets folder couldn't be found, so the menu can say where it looked.
        static string? assetWarning;

        /// Counts up while the title screen fades in from black at startup (osu!-style). <0 means the fade is done or not running.
        static float introFade = -1f;

        /// The game loads "Assets/..." and "Levels/..." relative to the working directory, which changes depending on
        /// how it's launched (dotnet run, the VS Code debugger, double-clicking the build). Walk up from the working
        /// directory and the executable until a folder containing Assets/ is found, and run from there. Running from
        /// the real project folder also means the editor saves into your real Levels/ folder, not a copy in bin/.

        static void FindGameFolder(string[] args)
        {
            int i = Array.IndexOf(args, "--root");
            var starts = new List<string>();
            if (i >= 0 && i + 1 < args.Length) starts.Add(args[i + 1]);
            
            // The executable's own folder comes first: it always lives inside the project (bin/Debug/net10.0),
            // whereas the working directory depends on how VS Code, a terminal or Finder launched the game.
            starts.Add(AppContext.BaseDirectory);
            starts.Add(Directory.GetCurrentDirectory());

            foreach (var start in starts)
            {
                var dir = new DirectoryInfo(Path.GetFullPath(start));
                for (int depth = 0; dir != null && depth < 6; depth++, dir = dir.Parent)
                {
                    // --- Skip any folder path that is inside a "bin" output directory ---
                    bool isBinFolder = dir.FullName.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) || 
                                       dir.FullName.EndsWith(Path.DirectorySeparatorChar + "bin");

                    if (Directory.Exists(Path.Combine(dir.FullName, "Assets")) && 
                        Directory.Exists(Path.Combine(dir.FullName, "Levels")) &&
                        !isBinFolder)
                    {
                        Directory.SetCurrentDirectory(dir.FullName);
                        Console.WriteLine("[Zimra] Game folder: " + dir.FullName);
                        if (!Directory.Exists(Path.Combine("Assets", "Fonts")))
                            assetWarning = "No Assets/Fonts folder in " + dir.FullName + ", using the default font.";
                        return;
                    }
                }
            }
            assetWarning = "Couldn't find the Assets and Levels folders. Put them next to Zimra.csproj. Looked from: " + AppContext.BaseDirectory;
            Console.WriteLine("[Zimra] " + assetWarning);
        }

        static int lastShownFps = -1;
        static string lastFpsText = "60 FPS";


        // Here's the moment we've all been waiting for: The main class!!!
        static void Main(string[] args)
        {
            FindGameFolder(args);
            // Real-time game: ask the GC to avoid blocking full (gen 2) collections while running. Young-generation
            // collections still happen (they're tiny), and StartLevel does a full collection at a safe moment.
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
#if DEV_TOOLS
            if (RunPracticeBakeCli(args)) return;
#endif
            Raylib.SetConfigFlags(ConfigFlags.Msaa4xHint);
            // 4096 frames (~46 ms per half-buffer) was too small: any frame that took longer than that (a GC pause, a
            // texture upload, a window event) starved the music stream and produced an audible pop. 16384 gives
            // ~186 ms of headroom; GetMusicTimePlayed() accounts for buffered frames, so note sync is unaffected.
            Raylib.InitWindow(1920, 1080, "Zimra");
            // Make the window invisible-but-shown while we set up. (Hiding the window
            // entirely breaks the fullscreen switch on macOS: a hidden window made
            // fullscreen never activates its app/Space when finally shown.) With opacity
            // 0 the app activates and takes the screen as normal, but the desktop just
            // sees the loading happen; the finished title screen then fades in
            // (see introFade in the main loop).
            Raylib.SetWindowOpacity(0f);
            Raylib.InitAudioDevice();
            Raylib.SetAudioStreamBufferSizeDefault(8192);
            MidiInput.Start();

            bool windowed = args.Contains("--windowed");
            if (!windowed)
            {
                int monitor = Raylib.GetCurrentMonitor();
                Raylib.SetWindowSize(Raylib.GetMonitorWidth(monitor), Raylib.GetMonitorHeight(monitor));
                Raylib.ToggleFullscreen();
                
            }
            screenWidth = Raylib.GetScreenWidth();
            screenHeight = Raylib.GetScreenHeight();

            int refresh = Raylib.GetMonitorRefreshRate(Raylib.GetCurrentMonitor());
            Raylib.SetTargetFPS(refresh >= 60 && refresh <= 120 ? refresh : 60);

            // int refresh = Raylib.GetMonitorRefreshRate(Raylib.GetCurrentMonitor());
            // Raylib.SetTargetFPS(Math.Clamp(refresh, 60, 240));
            Raylib.SetExitKey(KeyboardKey.F10);
            Rlgl.DisableBackfaceCulling();

            

            Ui.LoadFonts();     // before LoadAssets: the procedural note tag bakes its thumbnail with the game font
            LoadAssets();
            PreWarmShaders();   // compile all shader programs now, so the first gameplay frame doesn't stall
#if DEV_TOOLS
            Ui.MouseBlocked = m => currentState == GameState.Playing && editor.OwnsMouse(m);
            editor.Init();
#endif
            LoadScores();
            LoadSettings();
            LoadStoryProgress();
            LoadSkillStats();
            LoadGrooveBandit();
            InitPracticeAudio();
#if DEV_TOOLS
            ApplyCommandLine(args);
#endif

            // Everything is loaded: reveal the window and let the title screen fade in from black.
            Raylib.SetWindowOpacity(1f);
            introFade = 0f;

            while (!Raylib.WindowShouldClose() && !quitRequested)
            {
                screenWidth = Raylib.GetScreenWidth();
                screenHeight = Raylib.GetScreenHeight();
                bool wasLoadFrame = skipNextDt;
                skipNextDt = false;
                float dt = wasLoadFrame ? 0f : Math.Min(Raylib.GetFrameTime(), 0.1f);
                stateTime += dt;

                bool f11Pressed = Raylib.IsKeyPressed(KeyboardKey.F11);
#if DEV_TOOLS
                bool f1Pressed = Raylib.IsKeyPressed(KeyboardKey.F1);
#endif
                int queuedKey;
                while ((queuedKey = Raylib.GetKeyPressed()) != 0)
                {
                    if (queuedKey == (int)KeyboardKey.F11) f11Pressed = true;
#if DEV_TOOLS
                    else if (queuedKey == (int)KeyboardKey.F1) f1Pressed = true;
#endif
                }

                if (f11Pressed) Raylib.ToggleFullscreen();
#if DEV_TOOLS
                if (currentState == GameState.Playing && !isPracticeRun && f1Pressed)
                    editor.Toggle();
#endif

                UpdateMenuMusic(dt);

                Raylib.BeginDrawing();
                Raylib.ClearBackground(Theme.Background);

                switch (currentState)
                {
                    case GameState.MainMenu: DrawMainMenu(dt); break;
                    case GameState.LevelSelect: DrawLevelSelect(dt); break;
                    case GameState.WorldSelect: DrawWorldSelect(dt); break;
                    case GameState.LevelList: DrawLevelList(dt); break;
                    case GameState.CharacterSelect: DrawCharacterSelect(dt); break;
                    case GameState.Playing: UpdateAndDrawGameplay(dt); break;
                    case GameState.EndScreen: DrawEndScreen(dt); break;
                    case GameState.Cutscene: DrawCutscene(dt); break;
                    case GameState.PracticeRoom: DrawPracticeRoom(dt); break;
                    case GameState.GuidedPractice: DrawGuidedPractice(dt); break;
                }

#if DEV_TOOLS
                if (currentState == GameState.Playing) editor.Draw();
#endif
                DrawTransition(dt);
#if DEV_TOOLS
                int fps = Raylib.GetFPS();
                if (fps != lastShownFps) { lastShownFps = fps; lastFpsText = $"{fps} FPS"; }
                Ui.Text(lastFpsText, 12, 10, 22, Theme.Good, Ui.Body);
#endif

                // Startup fade-in from black (osu!-style): drawn over everything,
                // alpha eases to 0 over ~1.1s so the whole screen fades in as one.
                if (introFade >= 0f)
                {
                    introFade += dt;
                    const float introFadeDuration = 1.1f;
                    float a = 1f - Ease.OutCubic(Math.Min(introFade / introFadeDuration, 1f));
                    if (a <= 0f) introFade = -1f;
                    else Raylib.DrawRectangle(0, 0, screenWidth, screenHeight, new Color(0, 0, 0, (int)(a * 255)));
                }

                Raylib.EndDrawing();
                if (currentState == GameState.Playing && hasLevelMusic && musicStarted && !musicPaused)
                    Raylib.UpdateMusicStream(levelMusic);

#if DEV_TOOLS
                float rawDt = Raylib.GetFrameTime();
                if (currentState == GameState.Playing && rawDt > 0.025f)
                    Console.WriteLine($"[Hitch] {rawDt * 1000f:0.0}ms @ t={levelTimer:0.00}s | GC={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} | FX(rays={godRays.Current:0.0},bloom={bloom.Current:0.0},blur={motionBlur.Current:0.0}) | anims={activeAnimsScratch.Count}");
#endif

#if DEV_TOOLS
                // Rebuilding the level is done outside the draw pass.
                if (currentState == GameState.Playing && editor.TakeRebuildRequest(out string json, out float at))
                    StartLevel(currentMidiPath, json, at);
#endif
            }

            UnloadPracticeAudio();
            UnloadAssets();
            Ui.UnloadFonts();
            MidiInput.Stop();
            Raylib.UnloadSound(sfxButtonRegular);
            Raylib.UnloadSound(sfxButtonTransition);
            Raylib.CloseAudioDevice();
            Raylib.CloseWindow();
        }

        /// Developer shortcuts (Hax basically):  --level path/to/level.mid takes me straight into a level,
        /// --editor also opens the editor, --autoplay lets the game play by itself, --windowed skips fullscreen.

#if DEV_TOOLS
        static void ApplyCommandLine(string[] args)
        {
            autoplay = args.Contains("--autoplay");
            if (args.Contains("--reset-story")) { storyProgress = new(); SaveStoryProgress(); }
            int cs = Array.IndexOf(args, "--cutscene");   // --cutscene world1_intro plays one straight away
            if (cs >= 0 && cs + 1 < args.Length && CutsceneExists(args[cs + 1]))
                StartCutscene(new List<string> { args[cs + 1] }, () => SetState(GameState.MainMenu));
            int i = Array.IndexOf(args, "--level");
            if (i >= 0 && i + 1 < args.Length)
            {
                StartLevel(args[i + 1]);
                SetState(GameState.Playing);
                if (args.Contains("--editor")) editor.Toggle();
                int s = Array.IndexOf(args, "--seek");
                if (s >= 0 && s + 1 < args.Length && float.TryParse(args[s + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float t))
                    StartLevel(currentMidiPath, editor.HasLevel ? editor.GetPreviewJson() : null, t);
            }
            int sc = Array.IndexOf(args, "--screen");
            if (sc >= 0 && sc + 1 < args.Length)
            {
                switch (args[sc + 1])
                {
                    case "play": SetState(GameState.LevelSelect); break;
                    case "worlds": SetState(GameState.WorldSelect); break;
                    case "levels": SetState(GameState.LevelList); SelectLevel(0); break;
                    case "end":
                        StartLevel("Levels/World1/level1.mid");
                        score = 48250; maxCombo = 41; combo = 12;
                        judgeCounts[0] = 30; judgeCounts[1] = 8; judgeCounts[2] = 2; judgeCounts[3] = 3;
                        accuracySum = 30 + 8 / 3f + 2 / 6f; accuracyCount = 43;
                        FinishLevel(false);
                        break;
                }
            }
        }
#endif

        /// <summary>
        /// This is how the game knows what screen to get onto at any given time. The first two if statements control
        /// whether or not the music plays.
        /// </summary>

        static void SetState(GameState state)
        {
            // Finishing a level lets the song play on over the results screen; failing or quitting stops it.
            if (currentState == GameState.Playing && state != GameState.Playing)
            {
                if (state == GameState.EndScreen && !resultFailed && hasLevelMusic && musicStarted && !musicPaused) levelMusicTail = true;
                else StopLevelMusic();
            }
            // Leaving the results screen (replay, back to the map) cuts the song off.
            if (currentState == GameState.EndScreen && state != GameState.EndScreen && levelMusicTail)
            {
                levelMusicTail = false;
                StopLevelMusic();
            }
#if DEV_TOOLS
            if (currentState == GameState.PracticeRoom && state != GameState.PracticeRoom)
            {
                showAuditionPanel = false;
                StopAuditionLoop();
            }
#endif
            // Starting a level stops any preview straight away
            if (state == GameState.Playing) StopPreview();
            if (state == GameState.LevelList) previewConfigCache.Clear();
            currentState = state;
            stateTime = 0f;
            if (state != GameState.Playing) editor.IsOpen = false;
        }

        // =====================================================================
        //  Assets
        // =====================================================================
        static Texture2D LoadTex(params string[] candidates)
        {
            // if the file don't exist, just ignore this function. If it does, load it. Fairly simple really
            foreach (var path in candidates)
            {
                if (!File.Exists(path)) continue;
                var tex = Raylib.LoadTexture(path);
                Raylib.SetTextureFilter(tex, TextureFilter.Bilinear);
                return tex;
            }
            Console.WriteLine($"[Assets] Missing texture: {candidates[0]}");
            return default;
        }

        static void LoadAssets()
        {
            // Load all the music and sounds
            texHeadCrotchet = LoadTex("Assets/crotchet_head.png");
            texHeadMinim = LoadTex("Assets/minim_head.png");
            texHeadSemibreve = LoadTex("Assets/semibreve_head.png");
            texFlagQuaver = LoadTex("Assets/quaver_flag.png"); 
            texRestWhole = LoadTex("Assets/rest_whole.png");
            texRestHalf = LoadTex("Assets/rest_half.png");
            texRestQuarter = LoadTex("Assets/rest_quarter.png");
            texRestEighth = LoadTex("Assets/rest_eighth.png");
            texRestSixteenth = LoadTex("Assets/rest_sixteenth.png");
            texTrebleClef = LoadTex("Assets/treble_clef.png");
            texBassClef = LoadTex("Assets/bass_clef.png");
            texArrow = LoadTex("Assets/arrow.png");
            texSharp = LoadTex("Assets/sharp.png");
            texFlat = LoadTex("Assets/flat.png");
            texNatural = LoadTex("Assets/natural.png");
            texEnemy = LoadTex("Assets/Enemy Sprites/default_enemy.png", "Assets/Enemy Sprites/enemy_default.png",
                               "Assets/enemy_default.png", "Assets/default_enemy.png");
            sfxButtonRegular = Raylib.LoadSound("Assets/SFX/Retro4.mp3");
            sfxButtonTransition = Raylib.LoadSound("Assets/SFX/African4.mp3");
            Raylib.SetSoundVolume(sfxButtonRegular, 1.5f);
            Raylib.SetSoundVolume(sfxButtonTransition, 4.0f);

            string menuPath = "Assets/Music/Slushii x Tokyo Machine - BEWM.mp3";
            if (File.Exists(menuPath))
            {
                menuMusic = Raylib.LoadMusicStream(menuPath);
                menuMusic.Looping = true;
                hasMenuMusic = true;
                Raylib.SetMusicVolume(menuMusic, 0.4f);
            }

            InitGameplayResources();

            foreach (var dir in new[] { 
                "Assets", 
                Path.Combine("Assets", "Decorations"), 
                Path.Combine("Assets", "Backgrounds"), 
                Path.Combine("Assets", "Enemy Sprites"),
                Path.Combine("Assets", "Character Sprite Sheets"),
                Path.Combine("Assets", "Story", "Banter"),
                Path.Combine("Assets", "Story", "Banter", "Backgrounds")
            })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.GetFiles(dir, "*.png"))
                    GetTexture(Path.GetFileNameWithoutExtension(file), false);
            }

            ProceduralDecorations.RegisterAll(textureCache);
            Raylib.SetSoundVolume(sfxButtonRegular, 1.0f);
            Raylib.SetSoundVolume(sfxButtonTransition, 1.0f);
            
        }

        /// Loads Assets/[name].png once and caches it. Falls back to the arrow for decorations.
        public static Texture2D GetTexture(string? name, bool fallbackToArrow = true)
        {
            Texture2D fallback = fallbackToArrow ? texArrow : default;
            if (string.IsNullOrWhiteSpace(name)) return fallback;
            if (name == "arrow") return texArrow;
            if (Path.GetFileName(name) != name) return fallback;     // no folders / path tricks

            string key = Path.GetFileNameWithoutExtension(name);
            if (textureCache.TryGetValue(key, out var cached)) return cached.Id != 0 ? cached : fallback;

            string? path = new[] { 
                Path.Combine("Assets", key + ".png"), 
                Path.Combine("Assets", "Decorations", key + ".png"), 
                Path.Combine("Assets", "Backgrounds", key + ".png"),
                Path.Combine("Assets", "Enemy Sprites", key + ".png"),
                Path.Combine("Assets", "Character Sprite Sheets", key + ".png"),
                Path.Combine("Assets", "Story", "Banter", key + ".png"),
                Path.Combine("Assets", "Story", "Banter", "Backgrounds", key + ".png")
            }.FirstOrDefault(File.Exists);

            Texture2D tex = path != null ? Raylib.LoadTexture(path) : default;
            if (tex.Id != 0) Raylib.SetTextureFilter(tex, TextureFilter.Bilinear);
            textureCache[key] = tex;
            return tex.Id != 0 ? tex : fallback;
        }

        // Kinda self-explanatory, just deletes everything at the end
        static void UnloadAssets()
        {
            ProceduralDecorations.Unload();
            foreach (var t in new[] { texHeadCrotchet, texHeadMinim, texHeadSemibreve, texRestWhole, texFlagQuaver, texRestHalf, texRestQuarter,
                                      texRestEighth, texRestSixteenth, texTrebleClef, texBassClef, texArrow, texSharp, texFlat, texNatural, texEnemy })
                if (t.Id != 0) Raylib.UnloadTexture(t);

            // Backgrounds live in the same cache, so they are unloaded exactly once here.
            foreach (var t in textureCache.Values) if (t.Id != 0) Raylib.UnloadTexture(t);
            textureCache.Clear();

            if (hasMenuMusic) Raylib.UnloadMusicStream(menuMusic);
            StopPreview();
            lock (previewLoadLock) { PollReadyPreviews(); }
            UnloadLevelMusic();
        }

        // =====================================================================
        //  Audio
        // =====================================================================
        static bool InMenus => currentState is GameState.MainMenu or GameState.LevelSelect or GameState.WorldSelect or GameState.LevelList or GameState.EndScreen or GameState.Cutscene or GameState.CharacterSelect or GameState.PracticeRoom;

        // Who's playing in the menus. Only one of these is audible at a time; the others fade out.
        //  - the level song carrying on over the results screen after you finish a level,
        //  - a looping preview of the selected level on the level map,
        //  - otherwise the menu track.
        static bool levelMusicTail;
        static float menuVolume;

        static Music previewMusic;
        record LoadedPreview(int Gen, Music Music, byte[] Bytes, GCHandle Pin, string AudioPath, float Start, float Length, double Bpm);

        static byte[]? previewMusicBytes;
        static GCHandle previewMusicPin;
        static int previewLoadGen;
        static string previewRequestedAudio = "";
        static readonly object previewLoadLock = new();
        static readonly ConcurrentQueue<LoadedPreview> readyPreviews = new();
        static readonly Dictionary<string, LevelConfig?> previewConfigCache = new(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, (float[] Bars, double Bpm)> previewMidiCache = new(StringComparer.OrdinalIgnoreCase);
        static bool hasPreview;
        static string previewAudioPath = "";
        static float previewStart, previewLength, previewVolume;
        static double previewBpm = 120;
        static readonly Random previewRandom = new();
        const float PreviewSeamFade = 0.35f;

        static void UpdateMenuMusic(float dt)
        {
            PollReadyPreviews();
            // 1. Level song over the results screen: plays to the end, then the menu track comes back.
            bool tailPlaying = false;
            if (levelMusicTail)
            {
                if (currentState == GameState.EndScreen && hasLevelMusic)
                {
                    Raylib.UpdateMusicStream(levelMusic);
                    tailPlaying = Raylib.IsMusicStreamPlaying(levelMusic) &&
                                  Raylib.GetMusicTimePlayed(levelMusic) < Raylib.GetMusicTimeLength(levelMusic) - 0.05f;
                }
                if (!tailPlaying) { levelMusicTail = false; StopLevelMusic(); }
            }


            // 2. Level preview on the level map
            bool previewWanted = currentState == GameState.LevelList && hasPreview;
            if (hasPreview)
            {
                if (currentState != GameState.LevelList && previewVolume <= 0.01f) StopPreview();
                else UpdatePreview(dt, previewWanted);
            }

            // 3. Menu track: fades out under the other two, fades back in afterwards
            // A cutscene with its own music takes over from the menu track
            #if DEV_TOOLS
                bool auditionPlaying = auditionActive;
            #else
                bool auditionPlaying = false;
            #endif
            bool menuWanted = InMenus && !tailPlaying && !previewWanted && !auditionPlaying && !(currentState == GameState.Cutscene && hasCutsceneMusic);
            if (hasMenuMusic)
            {
                if (!InMenus)
                {
                    if (Raylib.IsMusicStreamPlaying(menuMusic)) Raylib.StopMusicStream(menuMusic);
                    menuVolume = 0f;
                }
                else
                {
                    menuVolume = Approach(menuVolume, menuWanted ? 0.2f : 0f, dt * (menuWanted ? 0.8f : 2.5f));
                    if (menuVolume > 0.001f)
                    {
                        if (!Raylib.IsMusicStreamPlaying(menuMusic)) Raylib.PlayMusicStream(menuMusic);
                        Raylib.SetMusicVolume(menuMusic, menuVolume);
                        Raylib.UpdateMusicStream(menuMusic);
                    }
                    else if (Raylib.IsMusicStreamPlaying(menuMusic)) Raylib.PauseMusicStream(menuMusic);
                }
            }

            // Menu visuals pulse to whatever is playing
            if (InMenus)
            {
                double beat;
                if (tailPlaying) beat = chart.BeatPosition(Raylib.GetMusicTimePlayed(levelMusic) + audioSyncOffset - AvLatency);
                else if (previewWanted) beat = Raylib.GetMusicTimePlayed(previewMusic) * previewBpm / 60.0;
                else beat = (hasMenuMusic ? Raylib.GetMusicTimePlayed(menuMusic) : Raylib.GetTime()) * MenuBpm / 60.0;
                float frac = (float)(beat - Math.Floor(beat));
                Ui.BeatPulse = MathF.Pow(1f - frac, 4f);
            }
            
        }

        static float Approach(float value, float target, float step) =>
            value < target ? Math.Min(target, value + step) : Math.Max(target, value - step);

        /// <summary>
        /// Starts a looping preview of a level's song: a random stretch from the middle of the song, a whole number
        /// of bars long (read from the MIDI) so the loop lands on the downbeat.
        /// </summary>
        static void StartPreview(string midiPath)
        {
            string? audio = FileExistsCached(midiPath) ? FindLevelAudio(midiPath) : null;
            if (audio == null) { StopPreview(); return; }
            if ((hasPreview && audio == previewAudioPath) || audio == previewRequestedAudio) return;

            int gen = Interlocked.Increment(ref previewLoadGen);
            previewRequestedAudio = audio;
            UnloadCurrentPreviewMusic();

            float offset = previewConfig?.AudioSyncOffset ?? 0f;
            string ext = Path.GetExtension(audio).ToLowerInvariant();

            Task.Run(() =>
            {
                try
                {
                    if (quitRequested || gen != Volatile.Read(ref previewLoadGen)) return;
                    byte[] bytes = File.ReadAllBytes(audio);
                    if (quitRequested || gen != Volatile.Read(ref previewLoadGen)) return;

                    lock (previewLoadLock)
                    {
                        if (quitRequested || gen != Volatile.Read(ref previewLoadGen)) return;

                        GCHandle pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                        Music music = Raylib.LoadMusicStreamFromMemory(ext, bytes);
                        if (music.FrameCount == 0)
                        {
                            pin.Free();
                            return;
                        }

                        float songLength = Raylib.GetMusicTimeLength(music);
                        var (start, length, bpm) = PickPreviewSection(midiPath, songLength);
                        start = Math.Clamp(start - offset, 0f, Math.Max(0f, songLength - 1f));

                        if (quitRequested || gen != Volatile.Read(ref previewLoadGen))
                        {
                            Raylib.UnloadMusicStream(music);
                            pin.Free();
                            return;
                        }

                        Raylib.SeekMusicStream(music, start);
                        readyPreviews.Enqueue(new LoadedPreview(gen, music, bytes, pin, audio, start, length, bpm));
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[Preview] Async load failed: " + ex.Message);
                }
            });
        }

        static void PollReadyPreviews()
        {
            while (readyPreviews.TryDequeue(out var p))
            {
                if (p.Gen != Volatile.Read(ref previewLoadGen) || currentState != GameState.LevelList)
                {
                    Raylib.UnloadMusicStream(p.Music);
                    if (p.Pin.IsAllocated) p.Pin.Free();
                    continue;
                }

                UnloadCurrentPreviewMusic();
                previewMusic = p.Music;
                previewMusic.Looping = true;
                previewMusicBytes = p.Bytes;
                previewMusicPin = p.Pin;
                hasPreview = true;
                previewAudioPath = p.AudioPath;
                previewStart = p.Start;
                previewLength = p.Length;
                previewBpm = p.Bpm;
                previewVolume = 0f;

                Raylib.SetMusicVolume(previewMusic, 0f);
                Raylib.PlayMusicStream(previewMusic);
            }
        }

        static (float start, float length, double bpm) PickPreviewSection(string midiPath, float songLength)
        {
            try
            {
                if (!previewMidiCache.TryGetValue(midiPath, out var cached))
                {
                    var tempo = Melanchall.DryWetMidi.Interaction.TempoMapManagingUtilities.GetTempoMap(MidiFile.Read(midiPath));
                    float BarTime(long bar) => (float)(Melanchall.DryWetMidi.Interaction.TimeConverter.ConvertTo<Melanchall.DryWetMidi.Interaction.MetricTimeSpan>(
                        new Melanchall.DryWetMidi.Interaction.BarBeatTicksTimeSpan(bar, 0, 0), tempo).TotalMicroseconds / 1_000_000.0);

                    var barList = new List<float>();
                    for (long b = 0; b < 2000; b++) { float t = BarTime(b); if (t > songLength) break; barList.Add(t); }
                    double parsedBpm = tempo.GetTempoAtTime(new Melanchall.DryWetMidi.Interaction.MidiTimeSpan(0)).BeatsPerMinute;
                    cached = (barList.ToArray(), parsedBpm);
                    previewMidiCache[midiPath] = cached;
                }

                var (bars, bpm) = cached;
                if (bars.Length > 8)
                {
                    float barLen = (bars[^1] - bars[0]) / (bars.Length - 1);
                    int n = 4;
                    while (n < 16 && n * barLen < 12f) n *= 2;
                    var candidates = Enumerable.Range(0, bars.Length - n).Where(i => i % 4 == 0 &&
                        bars[i] >= songLength * 0.25f && bars[i + n] <= songLength * 0.75f).ToList();
                    if (candidates.Count > 0)
                    {
                        int i = candidates[Random.Shared.Next(candidates.Count)];
                        return (bars[i], bars[i + n] - bars[i], bpm);
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine("[Preview] " + ex.Message); }

            float len = Math.Min(15f, songLength * 0.4f);
            float start = songLength * (0.3f + (float)Random.Shared.NextDouble() * 0.2f);
            return (Math.Min(start, Math.Max(0f, songLength - len)), len, 120);
        }

        static void UnloadCurrentPreviewMusic()
        {
            if (hasPreview)
            {
                Raylib.StopMusicStream(previewMusic);
                Raylib.UnloadMusicStream(previewMusic);
            }
            if (previewMusicPin.IsAllocated) previewMusicPin.Free();
            previewMusicBytes = null;
            hasPreview = false;
            previewAudioPath = "";
            previewVolume = 0f;
        }

        static void UpdatePreview(float dt, bool wanted)
        {
            Raylib.UpdateMusicStream(previewMusic);
            float t = Raylib.GetMusicTimePlayed(previewMusic);
            float loopEnd = previewStart + previewLength;
            if (t >= loopEnd || t < previewStart - 0.5f) { Raylib.SeekMusicStream(previewMusic, previewStart); t = previewStart; }

            // Quick dip at the loop seam so the jump back doesn't click
            float seam = Math.Min(Math.Clamp((loopEnd - t) / PreviewSeamFade, 0f, 1f), Math.Clamp((t - previewStart) / PreviewSeamFade + 0.15f, 0f, 1f));
            previewVolume = Approach(previewVolume, wanted ? 1f : 0f, dt * (wanted ? 1.2f : 3f));
            Raylib.SetMusicVolume(previewMusic, previewVolume * seam);
        }

        static void StopPreview()
        {
            Interlocked.Increment(ref previewLoadGen);
            previewRequestedAudio = "";
            UnloadCurrentPreviewMusic();
            PollReadyPreviews();
        }

        // =====================================================================
        //  Menu backdrop shared by every menu screen
        // =====================================================================
        static void DrawMenuBackdrop(float dt, string? worldBackground = null)
        {
            float kick = Ui.BeatPulse;
            Raylib.DrawRectangleGradientV(0, 0, screenWidth, screenHeight, Theme.BackgroundLight, Theme.Background);

            if (worldBackground != null)
            {
                Texture2D bg = GetTexture(worldBackground, false);
                if (bg.Id != 0)
                {
                    float scale = screenHeight / (float)bg.Height * (1.02f + kick * 0.012f);
                    float w = bg.Width * scale;
                    float scroll = (float)(Raylib.GetTime() * 30.0 % bg.Width) * scale;
                    float yOff = (screenHeight - bg.Height * scale) / 2f;
                    for (int i = 0; i < (int)(screenWidth / w) + 2; i++)
                        Raylib.DrawTextureEx(bg, new Vector2(-scroll + i * w, yOff), 0f, scale, new Color(80, 80, 100, 255));
                }
            }

            triangles.Update(dt, kick, screenWidth, screenHeight);
            triangles.Draw(kick);

            // Beat flash along the bottom edge
            Raylib.DrawRectangleGradientV(0, screenHeight - 160, screenWidth, 160, new Color(0, 0, 0, 0), Theme.WithAlpha(Theme.Accent, 0.10f + kick * 0.12f));
        }

        static void DrawScreenTitle(string title, string? subtitle = null)
        {
            float pop = Ease.OutBack(stateTime * 3f);
            Ui.Text(title, 60, 40, 64 * (0.85f + 0.15f * pop), Theme.Text);
            Raylib.DrawRectangle(60, 116, (int)(140 * Ease.OutCubic(stateTime * 2.5f)), 6, Theme.Accent);
            if (subtitle != null) Ui.Text(subtitle, 62, 130, 26, Theme.TextDim, Ui.Body);
        }

        static void DrawFooter(string left, string right)
        {
            Ui.Text(left, 24, screenHeight - 40, 22, Theme.TextFaint, Ui.Body);
            Ui.TextRight(right, screenWidth - 24, screenHeight - 40, 22, Theme.TextFaint, Ui.Body);
        }

        // =====================================================================
        //  Main menu
        // =====================================================================
        static void DrawMainMenu(float dt)
        {
            DrawMenuBackdrop(dt);
            float kick = Ui.BeatPulse;
            int cx = screenWidth / 2;
            var centre = new Vector2(cx, screenHeight * 0.34f);
            float intro = Ease.OutBack(stateTime * 1.6f);

            // Expanding beat rings
            double beat = hasMenuMusic ? Raylib.GetMusicTimePlayed(menuMusic) * MenuBpm / 60.0 : Raylib.GetTime() * 2;
            for (int k = 0; k < 3; k++)
            {
                float f = (float)((beat + k / 3.0) % 1.0);
                float r = 230 + f * 520;
                Raylib.DrawRing(centre, r - 3, r, 0, 360, 96, Theme.WithAlpha(Theme.Accent, (1 - f) * 0.28f));
            }

            // The "cookie": a big pulsing disc behind the logo
            float discR = (210 + kick * 14) * intro;
            Raylib.DrawCircleV(centre, discR + 18, Theme.WithAlpha(Theme.Accent, 0.18f + kick * 0.2f));
            Raylib.DrawCircleV(centre, discR, Theme.Accent);
            Raylib.DrawCircleV(centre, discR - 14, new Color(30, 30, 45, 255));
            float spin = (float)(Raylib.GetTime() * 25 % 360);
            for (int i = 0; i < 6; i++)
                Raylib.DrawRing(centre, discR - 40, discR - 28, spin + i * 60, spin + i * 60 + 32, 16, Theme.WithAlpha(Theme.Accent, 0.55f));

            Ui.TextGlow("ZIMRA", centre + new Vector2(0, 6), 150, intro * (1f + kick * 0.06f), Theme.Text, Theme.Accent, 1f + kick);
            Ui.TextCentered("play the music. fight the beat.", cx, centre.Y + discR + 34, 28, Theme.TextDim, Ui.Body);

            float by = centre.Y + discR + 100;
            float slide = (1 - Ease.OutCubic((stateTime - 0.15f) * 2.5f)) * 80;
            if (Ui.Button(new Rectangle(cx - 250, by + slide, 500, 96), "Play"))
                BeginTransition(() => SetState(GameState.LevelSelect));
            if (Ui.Button(new Rectangle(cx - 250, by + 124 + slide * 1.5f, 500, 96), "Quit"))
                BeginTransition(() => quitRequested = true);
                

            if (Raylib.IsKeyPressed(KeyboardKey.Enter)) BeginTransition(() => SetState(GameState.LevelSelect));

            DrawFooter(MidiInput.Status + "   (R to rescan)", "F11 fullscreen   F10 quit");
            if (assetWarning != null)
            {
                int sw = Raylib.GetScreenWidth();
                var box = new Rectangle(40, 24, sw - 80, 56);
                Raylib.DrawRectangleRounded(box, 0.3f, 8, new Color(30, 30, 45, 230));
                Raylib.DrawRectangleRoundedLinesEx(box, 0.3f, 8, 2, Theme.Accent);
                Ui.Text(Ui.Fit(assetWarning, box.Width - 40, 22, Ui.Body), box.X + 20, box.Y + 16, 22, Theme.Text, Ui.Body);
            }
            if (Raylib.IsKeyPressed(KeyboardKey.R)) MidiInput.Restart();
        }

        static void DrawLevelSelect(float dt)
        {
            DrawMenuBackdrop(dt);
            DrawScreenTitle("PLAY", "Choose what to play");
            int cx = screenWidth / 2, cy = screenHeight / 2;

            if (Ui.Button(new Rectangle(cx - 260, cy - 185, 520, 96), "Story Mode"))
            {
                practiceReturnStoryPath = null;
                GoWithStory(() => SetState(GameState.WorldSelect), "prologue");
            }

            var practiceBtn = new Rectangle(cx - 260, cy - 65, 520, 96);
            if (Ui.Button(practiceBtn, "Practice Mode"))
                BeginTransition(() => SetState(GameState.PracticeRoom));

            int recCount = RecommendedSkillCount();
            if (recCount > 0)
            {
                string pillText = $"{recCount} SUGGESTED";
                var pm = Ui.Measure(pillText, 20, Ui.Body);
                var pill = new Rectangle(practiceBtn.X + practiceBtn.Width - pm.X - 36, practiceBtn.Y - 12, pm.X + 26, 30);
                Raylib.DrawRectangleRounded(pill, 0.5f, 8, Theme.Gold);
                Ui.TextCentered(pillText, pill.X + pill.Width / 2f, pill.Y + 4, 20, Theme.Background, Ui.Body);
            }

            if (Ui.Button(new Rectangle(cx - 260, cy + 55, 520, 96), "Character Select"))
                BeginTransition(() => { stateBeforeRoster = currentState; SetState(GameState.CharacterSelect); });

            if (Ui.Button(new Rectangle(cx - 260, cy + 175, 520, 96), "Back") || BackPressed())
                BeginTransition(() => SetState(GameState.MainMenu));

            if (Raylib.IsKeyPressed(KeyboardKey.Enter))
            {
                practiceReturnStoryPath = null;
                GoWithStory(() => SetState(GameState.WorldSelect), "prologue");
            }

            DrawFooter(MidiInput.Status, "Enter select   Esc back");
        }

        static bool BackPressed() => !isTransitioning && (Raylib.IsKeyPressed(KeyboardKey.Escape) || Raylib.IsKeyPressed(KeyboardKey.Backspace));

        static void DrawCharacterSelect(float dt)
        {
            DrawMenuBackdrop(dt);
            DrawScreenTitle("Character Select", "Choose your fighters");
            int cx = screenWidth / 2, cy = screenHeight / 2;

            int panelW = 480, panelH = 550;
            var treblePanel = new Rectangle(cx - panelW - 40, cy - panelH / 2f - 40, panelW, panelH);
            var bassPanel = new Rectangle(cx + 40, cy - panelH / 2f - 40, panelW, panelH);

            Ui.Panel(treblePanel);
            Ui.Panel(bassPanel);

            Ui.TextCentered("TREBLE (MELODY)", treblePanel.X + panelW / 2f, treblePanel.Y + 40, 32, Theme.Accent);
            Ui.TextCentered("BASS (RHYTHM)", bassPanel.X + panelW / 2f, bassPanel.Y + 40, 32, Theme.Accent);

            DrawCharacterList(treblePanel, true);
            DrawCharacterList(bassPanel, false);

            // Unified Confirm button that returns you to wherever you came from
            if (Ui.Button(new Rectangle(cx - 200, screenHeight - 120, 400, 70), "Confirm") || BackPressed() || Raylib.IsKeyPressed(KeyboardKey.Enter))
            {
                BeginTransition(() => SetState(stateBeforeRoster));
            }
            
            DrawFooter(MidiInput.Status, "Enter confirm   Esc back");
        }

        static void DrawCharacterList(Rectangle panel, bool isTreble)
        {
            string currentSelection = isTreble ? activeTrebleChar : activeBassChar;
            int i = 0;
            
            foreach (var profile in CharacterRoster.Values)
            {
                var rect = new Rectangle(panel.X + 40, panel.Y + 100 + i * 120, panel.Width - 80, 100);
                bool isSelected = currentSelection == profile.Name;
                bool hovered = Raylib.CheckCollisionPointRec(Raylib.GetMousePosition(), rect);

                // Draw Custom Box
                if (isSelected)
                {
                    Raylib.DrawRectangleRounded(rect, 0.2f, 10, Theme.WithAlpha(profile.Color, 0.2f));
                    Raylib.DrawRectangleRoundedLinesEx(rect, 0.2f, 10, 3, profile.Color);
                }
                else
                {
                    Raylib.DrawRectangleRoundedLinesEx(rect, 0.2f, 10, 2, Theme.WithAlpha(Theme.TextFaint, 0.3f));
                    if (hovered) Raylib.DrawRectangleRounded(rect, 0.2f, 10, Theme.WithAlpha(Color.White, 0.05f));
                }

                // Handle Clicks
                if (hovered && Raylib.IsMouseButtonPressed(MouseButton.Left))
                {
                    Raylib.PlaySound(sfxButtonRegular);
                    if (isTreble) activeTrebleChar = profile.Name;
                    else activeBassChar = profile.Name;
                }

                // Draw Text
                Ui.Text(profile.Name, rect.X + 110, rect.Y + 24, 36, isSelected ? Color.White : Theme.TextFaint);
                Ui.Text(profile.Projectile.ToString() + " Weapon", rect.X + 110, rect.Y + 64, 22, Theme.TextDim, Ui.Body);

                // Draw Sprite Preview
                Texture2D tex = GetTexture(profile.Name);
                if (tex.Id != 0)
                {
                    float frameW = 654f, frameH = 675f;
                    int frame = (((int)(stateTime * 12f) % 10) + 10) % 10; // Loop run animation
                    var source = new Rectangle(frame * frameW, 0, frameW, frameH);
                    float scale = 80f / frameH;
                    var dest = new Rectangle(rect.X + 15, rect.Y + 10, frameW * scale, frameH * scale);
                    
                    Raylib.DrawTexturePro(tex, source, dest, Vector2.Zero, 0f, isSelected ? Color.White : Theme.TextFaint);
                }
                
                i++;
            }
        }

        // =====================================================================
        //  World select
        // =====================================================================
        static void DrawWorldSelect(float dt)
        {
            WorldInfo world = worlds[selectedWorld - 1];
            DrawMenuBackdrop(dt, world.BackgroundImage);
            DrawScreenTitle("WORLDS", "Pick a planet");
            int cx = screenWidth / 2, cy = screenHeight / 2;

            void Change(int delta)
            {
                int next = Math.Clamp(selectedWorld + delta, 1, worlds.Length);
                if (next == selectedWorld) return;
                selectedWorld = next;
                worldSlide = delta;
            }

            if (Raylib.IsKeyPressed(KeyboardKey.Right)) Change(1);
            if (Raylib.IsKeyPressed(KeyboardKey.Left)) Change(-1);
            if (selectedWorld > 1 && Ui.Button(new Rectangle(60, cy - 75, 90, 150), "<")) Change(-1);
            if (selectedWorld < worlds.Length && Ui.Button(new Rectangle(screenWidth - 150, cy - 75, 90, 150), ">")) Change(1);
            worldSlide = Ease.Damp(worldSlide, 0, 12f, dt);

            int panelW = 760, panelH = 480;
            float offset = worldSlide * 160f;
            var panel = new Rectangle(cx - panelW / 2f + offset, cy - panelH / 2f, panelW, panelH);
            Ui.Panel(panel);

            float alpha = 1f - Math.Min(1f, Math.Abs(worldSlide));
            Color A(Color c) => Theme.WithAlpha(c, 0.3f + 0.7f * alpha);
            float px = panel.X + panelW / 2f;

            Ui.TextCentered($"WORLD {selectedWorld}", px, panel.Y + 36, 30, A(Theme.TextDim));
            Ui.TextCentered(world.Name, px, panel.Y + 78, 84 * (1 + Ui.BeatPulse * 0.03f), A(Theme.Text));
            Ui.TextCentered(world.Theme, px, panel.Y + 186, 30, A(Color.SkyBlue), Ui.Body);
            float ly = panel.Y + 242;
            foreach (var line in world.Description.Split('\n'))
            {
                Ui.TextCentered(line.Trim(), px, ly, 26, A(Theme.TextDim), Ui.Body);
                ly += 34;
            }

            // Page dots
            for (int i = 0; i < worlds.Length; i++)
            {
                var c = new Vector2(px + (i - (worlds.Length - 1) / 2f) * 28, panel.Y + panelH - 132);
                Raylib.DrawCircleV(c, i == selectedWorld - 1 ? 8 : 5, i == selectedWorld - 1 ? Theme.Accent : Theme.TextFaint);
            }

            // First visit to a world plays its intro (Story/world1_intro.json etc.)
            void OpenWorld() { SetState(GameState.LevelList); selectedLevelIndex = -1; selectedLevelPath = ""; previewConfig = null; }
            string introId = $"world{selectedWorld}_intro";
            if (Ui.Button(new Rectangle(px - 170, panel.Y + panelH - 100, 340, 66), "ENTER WORLD") || Raylib.IsKeyPressed(KeyboardKey.Enter))
                GoWithStory(OpenWorld, introId);

            // Rewatch the story for this world once it's been seen (world 1 includes the prologue)
            if (CutsceneSeen(introId) && CutsceneExists(introId) &&
                Ui.Button(new Rectangle(panel.X + panelW - 210, panel.Y + 24, 180, 50), "Replay story", true, 24))
            {
                string outroId = $"world{selectedWorld}_outro";
                if (selectedWorld == 1) GoWithStory(() => SetState(GameState.WorldSelect), true, "prologue", introId, outroId);
                else GoWithStory(() => SetState(GameState.WorldSelect), true, introId, outroId);
            }

            if (Ui.Button(new Rectangle(cx - 110, screenHeight - 120, 220, 60), "Back") || BackPressed())
                BeginTransition(() => SetState(GameState.LevelSelect));

            if (Ui.Button(new Rectangle(screenWidth - 180, 40, 140, 50), "Character Select", true, 26))
                BeginTransition(() => { stateBeforeRoster = currentState; SetState(GameState.CharacterSelect); });

            DrawFooter(MidiInput.Status, "Left/Right switch   Enter open   Esc back");
        }

        // =====================================================================
        //  Level list (map)
        // =====================================================================
        // ---------------- Difficulties ----------------
        record DifficultyDef(string Title, string Sub, string[] Suffixes, Color Tint);

        static readonly DifficultyDef[] Difficulties =
        {
            new("RIPPLE",    "(Easy)",   new[] { "_ripple", "_easy" },       Theme.Perfect),
            new("PULSE",     "(Normal)", new[] { "_pulse", "_normal", "" },  Theme.Good),
            new("SURGE",     "(Hard)",   new[] { "_surge", "_hard" },        Theme.Okay),
            new("SHOCKWAVE", "(Expert)", new[] { "_shockwave", "_expert" },  Theme.Accent),
        };
        static string LevelPath(int world, int index) => $"Levels/World{world}/level{index + 1}.mid";

        static string? GetDifficultyMidiPath(int world, int index, int diffIndex)
        {
            string folder = $"Levels/World{world}";
            string baseName = $"level{index + 1}";
            foreach (var suffix in Difficulties[diffIndex].Suffixes)
            {
                string candidate = $"{folder}/{baseName}{suffix}.mid";
                if (FileExistsCached(candidate)) return candidate;
            }
            return null;
        }

        public static string BaseLevelPath(string midiPath)
        {
            if (string.IsNullOrEmpty(midiPath)) return midiPath;
            string dir = Path.GetDirectoryName(midiPath) ?? "";
            string name = Path.GetFileNameWithoutExtension(midiPath);
            string ext = Path.GetExtension(midiPath);

            foreach (var d in Difficulties)
            {
                foreach (var suf in d.Suffixes)
                {
                    if (!string.IsNullOrEmpty(suf) && name.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                    {
                        name = name[..^suf.Length];
                        return string.IsNullOrEmpty(dir) ? name + ext : $"{dir}/{name}{ext}".Replace('\\', '/');
                    }
                }
            }
            return midiPath;
        }
        

        static void SelectLevel(int index)
        {
            selectedLevelIndex = index;

            // Keep current difficulty if available on this level; otherwise pick the first available difficulty
            string? diffPath = GetDifficultyPath(selectedWorld, index, selectedDifficulty);
            if (diffPath == null)
            {
                foreach (var d in DifficultyDefs)
                {
                    diffPath = GetDifficultyPath(selectedWorld, index, d.diff);
                    if (diffPath != null) { selectedDifficulty = d.diff; break; }
                }
            }

            selectedLevelPath = diffPath ?? LevelPath(selectedWorld, index);
            string baseJson = Path.ChangeExtension(GetBaseLevelPath(selectedLevelPath), ".json");
            if (!previewConfigCache.TryGetValue(baseJson, out previewConfig))
                previewConfigCache[baseJson] = previewConfig = LevelLoader.PeekConfig(baseJson);
            StartPreview(selectedLevelPath);
            previewSlide = 1f;

            // Reset banter when switching levels
            banterPlaying = false;
            banterLineIndex = 0;
            banterLineTimer = 0f;
        }

        static void DrawLevelList(float dt)
        {
            WorldInfo world = worlds[Math.Clamp(selectedWorld - 1, 0, worlds.Length - 1)];
            DrawMenuBackdrop(dt, world.BackgroundImage);
            DrawScreenTitle(world.Name.ToUpper(), $"World {selectedWorld}   |   {world.Theme}");
            int cx = screenWidth / 2, cy = screenHeight / 2;

            int mapX = 120, mapY = 210, mapW = cx - 160, mapH = screenHeight - 400;
            Vector2 P(int i) => new(mapX + world.Map[i].X * mapW, mapY + world.Map[i].Y * mapH);
            float time = (float)Raylib.GetTime();

            // Marching dotted path
            for (int i = 0; i < world.Map.Length - 1; i++)
            {
                Vector2 a = P(i), b = P(i + 1);
                float dist = Vector2.Distance(a, b);
                int dots = Math.Max(1, (int)(dist / 26f));
                for (int d = 0; d <= dots; d++)
                {
                    float t = (float)d / dots;
                    float wave = 0.5f + 0.5f * MathF.Sin((i * dots + d) * 0.6f - time * 6f);
                    Raylib.DrawCircleV(Vector2.Lerp(a, b, t), 4 + wave * 2, Theme.WithAlpha(Theme.Accent, 0.35f + 0.4f * wave));
                }
            }

            // Level nodes
            for (int i = 0; i < world.Map.Length; i++)
            {
                Vector2 pos = P(i);
                bool exists = AnyDifficultyExists(selectedWorld, i);
                int size = i == world.Map.Length - 1 ? 110 : 82;
                float appear = Ease.OutBack((stateTime - i * 0.04f) * 3f);
                float s = size * appear;
                var rect = new Rectangle(pos.X - s / 2, pos.Y - s / 2, s, s);

                if (i == selectedLevelIndex)
                {
                    float r = size * 0.8f + Ui.BeatPulse * 10;
                    Raylib.DrawRing(pos, r, r + 5, 0, 360, 48, Theme.WithAlpha(Theme.Accent, 0.8f));
                }

                if (Ui.Button(rect, exists ? (i + 1).ToString() : "-", exists, size * 0.42f, $"node{i}"))
                    SelectLevel(i);

                if (exists)
                {
                    string[] rankOrder = { "S", "A", "B", "C", "D", "F" };
                    string? topRank = null;
                    int bestRankIdx = rankOrder.Length;

                    for (int d = 0; d < Difficulties.Length; d++)
                    {
                        string? dMidi = GetDifficultyMidiPath(selectedWorld, i, d);
                        if (dMidi != null && bestScores.TryGetValue(dMidi, out var sc))
                        {
                            int idx = Array.IndexOf(rankOrder, sc.Rank);
                            if (idx >= 0 && idx < bestRankIdx)
                            {
                                bestRankIdx = idx;
                                topRank = sc.Rank;
                            }
                        }
                    }

                    if (topRank != null)
                    {
                        var badge = new Vector2(pos.X + s / 2 - 6, pos.Y - s / 2 + 6);
                        Raylib.DrawCircleV(badge, 18, RankColor(topRank));
                        Ui.TextCentered(topRank, badge.X, badge.Y - 13, 26, Theme.Background);
                    }
                }
            }

            if (Ui.Button(new Rectangle(60, screenHeight - 120, 220, 60), "Back") || BackPressed())
                BeginTransition(() => SetState(GameState.WorldSelect));

            // Preview + Scene panels
            if (selectedLevelIndex >= 0)
            {
                previewSlide = Ease.Damp(previewSlide, 0, 14f, dt);
                bool exists = FileExistsCached(selectedLevelPath);
                int panelW = 560;
                float slideX = cx + 120 + previewSlide * 120;

                // 1. Top Card: Scene & Banter Viewport (sits cleanly below the Roster button)
                var scenePanel = new Rectangle(slideX, cy - 425, panelW, 340);
                DrawBanterViewport(scenePanel, world, exists, dt);

                // 2. Bottom Card: Level Info, Difficulty Selector & Play Button
                int panelH = 490;
                var panel = new Rectangle(slideX, cy - 65, panelW, panelH);
                Ui.Panel(panel);

                float x = panel.X + 40, y = panel.Y + 24;
                Ui.Text($"LEVEL {selectedLevelIndex + 1}", x, y, 24, Theme.Accent);

                string[] allNodeStories = LevelStoryIds(selectedWorld, selectedLevelIndex)
                    .Concat(LevelOutroStoryIds(selectedWorld, selectedLevelIndex))
                    .Where(CutsceneExists)
                    .ToArray();
                if (exists && allNodeStories.Length > 0 &&
                    Ui.Button(new Rectangle(panel.X + panelW - 235, panel.Y + 24, 155, 38), "Replay Story", true, 20))
                {
                    GoWithStory(() => SetState(GameState.LevelList), true, allNodeStories);
                }
                string name = exists ? (previewConfig?.SongName ?? Path.GetFileNameWithoutExtension( GetBaseLevelPath(selectedLevelPath) )) : "Coming soon";
                Ui.Text(Ui.Fit(name, panelW - 80, 46), x, y + 26, 46, Theme.Text);
                
                bool hoveringTip = false;

                if (exists)
                {
                    Ui.Text($"Artist   {previewConfig?.Author ?? "Unknown"}", x, y + 84, 26, Theme.TextDim, Ui.Body);
                    Ui.Text($"Genre    {previewConfig?.Genre ?? "Unknown"}", x, y + 116, 26, Theme.TextDim, Ui.Body);

                    // --- DIFFICULTY SELECTOR BUTTONS (Ripple / Pulse / Surge / Shockwave) ---
                    float diffY = y + 158;
                    float gap = 8f;
                    float btnW = (panelW - 80 - gap * 3) / 4f;
                    float btnH = 56f;

                    for (int d = 0; d < DifficultyDefs.Length; d++)
                    {
                        var (diff, title, sub, _) = DifficultyDefs[d];
                        string? dPath = GetDifficultyPath(selectedWorld, selectedLevelIndex, diff);
                        bool hasChart = dPath != null;
                        bool isSel = selectedDifficulty == diff && hasChart;

                        var btnRect = new Rectangle(x + d * (btnW + gap), diffY, btnW, btnH);
                        bool hover = hasChart && Raylib.CheckCollisionPointRec(Raylib.GetMousePosition(), btnRect);
                        Color dCol = DifficultyColor(diff);

                        Color fill = isSel ? Theme.WithAlpha(dCol, 0.28f)
                                   : hover ? Theme.WithAlpha(dCol, 0.14f)
                                   : new Color(20, 22, 36, (int)(hasChart ? 220 : 110));
                        Color border = isSel ? dCol
                                     : hover ? Theme.WithAlpha(dCol, 0.8f)
                                     : Theme.WithAlpha(Theme.TextFaint, hasChart ? 0.35f : 0.15f);

                        Raylib.DrawRectangleRounded(btnRect, 0.25f, 8, fill);
                        Raylib.DrawRectangleRoundedLinesEx(btnRect, 0.25f, 8, isSel ? 2.5f : 1.5f, border);

                        // Top Line: Novel Name (RIPPLE / PULSE / SURGE / SHOCKWAVE)
                        Color titleCol = !hasChart ? Theme.WithAlpha(Theme.TextFaint, 0.4f) : isSel ? Color.White : dCol;
                        Ui.TextCentered(title, btnRect.X + btnW / 2f, btnRect.Y + 8, 19, titleCol);

                        // Bottom Line: Standard Name ((Easy) / (Normal) / (Hard) / (Expert))
                        Color subCol = !hasChart ? Theme.WithAlpha(Theme.TextFaint, 0.35f) : isSel ? Theme.Text : Theme.TextDim;
                        Ui.TextCentered(sub, btnRect.X + btnW / 2f, btnRect.Y + 31, 16, subCol, Ui.Body);

                        if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left) && dPath != null)
                        {
                            Raylib.PlaySound(sfxButtonRegular);
                            selectedDifficulty = diff;
                            selectedLevelPath = dPath;
                        }
                    }

                    // --- DRAW THE TIP ICON ---
                    if (!string.IsNullOrWhiteSpace(previewConfig?.Tip))
                    {
                        var tipRect = new Rectangle(panel.X + panelW - 70, panel.Y + 24, 40, 40);
                        Vector2 mouse = Raylib.GetMousePosition();
                        hoveringTip = Raylib.CheckCollisionPointRec(mouse, tipRect);
                        
                        Raylib.DrawCircleV(new Vector2(tipRect.X + 20, tipRect.Y + 20), 20, hoveringTip ? Theme.Accent : Theme.ButtonFill);
                        Raylib.DrawCircleLines((int)tipRect.X + 20, (int)tipRect.Y + 20, 20, hoveringTip ? Color.White : Theme.Accent);
                        Ui.TextCentered("?", tipRect.X + 20, tipRect.Y + 7, 28, Theme.Text, Ui.Body);
                    }

                    if (bestScores.TryGetValue(selectedLevelPath, out var best))
                    {
                        Ui.Text("PERSONAL BEST", x, y + 232, 22, Theme.TextFaint);
                        Ui.Text($"{best.Score:N0}", x, y + 258, 44, Theme.Text);
                        Ui.Text($"{best.Accuracy:0.00}%   {best.MaxCombo}x", x, y + 306, 24, Theme.TextDim, Ui.Body);
                        Ui.TextRight(best.Rank, panel.X + panelW - 44, y + 230, 96, RankColor(best.Rank));
                    }
                    else Ui.Text("Not played on this difficulty yet", x, y + 256, 26, Theme.TextFaint, Ui.Body);
                }
                else Ui.Text("Add " + Path.GetFileName(LevelPath(selectedWorld, selectedLevelIndex)) + " to unlock this level.", x, y + 110, 24, Theme.TextDim, Ui.Body);

                if (Ui.Button(new Rectangle(panel.X + 40, panel.Y + panelH - 84, panelW - 80, 62), "PLAY LEVEL", exists) ||
                    (exists && Raylib.IsKeyPressed(KeyboardKey.Enter)))
                {
                    string path = selectedLevelPath;
                    GoWithStory(() => { StartLevel(path); SetState(GameState.Playing); }, LevelStoryIds(selectedWorld, selectedLevelIndex));
                }

                // --- DRAW THE TOOLTIP ON TOP OF EVERYTHING ELSE ---
                if (hoveringTip)
                {
                    string tipText = previewConfig!.Tip!;
                    float tipW = 380;
                    var lines = new List<string>();
                    
                    foreach (var paragraph in tipText.Replace("\\n", "\n").Split('\n'))
                    {
                        string currentLine = "";
                        foreach (var word in paragraph.Split(' '))
                        {
                            string testLine = currentLine.Length == 0 ? word : currentLine + " " + word;
                            if (Ui.Measure(testLine, 22, Ui.Body).X > tipW - 40 && currentLine.Length > 0)
                            {
                                lines.Add(currentLine);
                                currentLine = word;
                            }
                            else currentLine = testLine;
                        }
                        if (currentLine.Length > 0) lines.Add(currentLine);
                    }

                    float tipH = lines.Count * 26 + 30;
                    Vector2 mouse = Raylib.GetMousePosition();
                    var box = new Rectangle(mouse.X - tipW - 10, mouse.Y - tipH / 2, tipW, tipH);
                    if (box.X < 0) box.X = mouse.X + 20;

                    Ui.Panel(box, 0.1f, 3f);
                    for (int i = 0; i < lines.Count; i++)
                    {
                        Ui.Text(lines[i], box.X + 20, box.Y + 15 + i * 26, 22, Theme.Text, Ui.Body);
                    }
                }
            }

            if (Ui.Button(new Rectangle(screenWidth - 180, 40, 140, 50), "Character Select", true, 26))
                BeginTransition(() => { stateBeforeRoster = currentState; SetState(GameState.CharacterSelect); });

            DrawFooter(MidiInput.Status, "Click a level   Enter play   Esc back");
        }

        static void DrawBanterViewport(Rectangle box, WorldInfo world, bool levelExists, float dt)
        {
            Ui.Panel(box);
            var inner = Ui.Inset(box, 6);
            float time = (float)Raylib.GetTime();

            var lines = GetBanterLines();
            bool hasBanter = levelExists && lines.Length > 0;
            if (!hasBanter) banterPlaying = false;

            // Smoothly transition between 0 (PreviewImage scene) and 1 (character banter)
            banterTransition = Ease.Damp(banterTransition, banterPlaying ? 1f : 0f, 10f, dt);

            // Auto-advance timer for the current line
            if (banterPlaying && lines.Length > 0)
            {
                var current = lines[banterLineIndex];
                float typeDuration = current.Text.Length / 42f;
                float totalLineDuration = typeDuration + 2.4f; // 2.4s reading hold after typing finishes

                banterLineTimer += dt;
                if (banterLineTimer >= totalLineDuration)
                {
                    banterLineTimer = 0f;
                    banterLineIndex++;
                    if (banterLineIndex >= lines.Length)
                    {
                        banterPlaying = false;
                        banterLineIndex = 0;
                    }
                }
            }

            Raylib.BeginScissorMode((int)inner.X, (int)inner.Y, (int)inner.Width, (int)inner.Height);

            // 1. Base World Backdrop
            Raylib.DrawRectangleGradientV((int)inner.X, (int)inner.Y, (int)inner.Width, (int)inner.Height,
                new Color(28, 34, 58, 255), new Color(12, 15, 26, 255));

            Texture2D worldBg = GetTexture(world.BackgroundImage, false);
            if (worldBg.Id != 0)
            {
                float scale = Math.Max(inner.Width / worldBg.Width, inner.Height / worldBg.Height) * (1.05f + banterTransition * 0.08f);
                float w = worldBg.Width * scale;
                float scrollSpeed = 28f * (1f - banterTransition * 0.85f);
                float scroll = (time * scrollSpeed) % w;
                byte bright = (byte)(185 - banterTransition * 55);
                for (int i = 0; i < 2; i++)
                {
                    Raylib.DrawTextureEx(worldBg, new Vector2(inner.X - scroll + i * w, inner.Y), 0f, scale,
                        new Color(bright, bright, (byte)(bright + 15), (byte)255));
                }
            }

            // Ground plane
            float groundY = inner.Y + inner.Height - 54;
            Raylib.DrawRectangleGradientV((int)inner.X, (int)groundY, (int)inner.Width, 54,
                new Color(14, 16, 28, 200), new Color(8, 10, 18, 250));
            Raylib.DrawLineEx(new Vector2(inner.X, groundY), new Vector2(inner.X + inner.Width, groundY), 2, Theme.WithAlpha(Theme.Accent, 0.45f));

            // 2. Check if the level has a dedicated PreviewImage (e.g. "auvora_river" in Assets/Story/Banter/)
            Texture2D sceneTex = !string.IsNullOrWhiteSpace(previewConfig?.PreviewImage)
                ? GetTexture(previewConfig.PreviewImage, false)
                : default;

            // Extract the two speakers from the banter script
            string leftChar = "Tehilo", rightChar = "Elyra";
            if (lines.Length > 0)
            {
                var uniqueSpeakers = lines.Select(l => l.Speaker).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (uniqueSpeakers.Count > 0) leftChar = uniqueSpeakers[0];
                if (uniqueSpeakers.Count > 1) rightChar = uniqueSpeakers[1];
            }
            string activeSpeaker = banterPlaying && lines.Length > 0 ? lines[banterLineIndex].Speaker : "";

            if (sceneTex.Id != 0)
            {
                // Keep the custom scene background visible, dimming it slightly during banter
                float scale = Math.Max(inner.Width / sceneTex.Width, inner.Height / sceneTex.Height);
                float w = sceneTex.Width * scale, h = sceneTex.Height * scale;
                var dest = new Rectangle(inner.X + (inner.Width - w) / 2f, inner.Y + (inner.Height - h) / 2f, w, h);
                byte b = (byte)(255 - banterTransition * 80);
                Raylib.DrawTexturePro(sceneTex, new Rectangle(0, 0, sceneTex.Width, sceneTex.Height), dest, Vector2.Zero, 0f,
                    new Color(b, b, b, (byte)255));

                if (banterTransition > 0.01f)
                {
                    DrawViewportCharacter(leftChar, isLeft: true, activeSpeaker, inner, groundY, time);
                    DrawViewportCharacter(rightChar, isLeft: false, activeSpeaker, inner, groundY, time);
                }
            }
            else
            {
                // Fallback if no PreviewImage is set: show the characters walking, then stopping to talk
                DrawViewportCharacter(leftChar, isLeft: true, activeSpeaker, inner, groundY, time);
                DrawViewportCharacter(rightChar, isLeft: false, activeSpeaker, inner, groundY, time);
            }

            // 3. Ambient Location Tag (fades out when banter starts)
            if (banterTransition < 0.95f)
            {
                float tagAlpha = 1f - banterTransition;
                // Use the custom location name if one exists, otherwise default to SECTOR #
                string sectorText = !string.IsNullOrWhiteSpace(previewConfig?.LocationName)
                    ? previewConfig.LocationName.ToUpper()
                    : $"SECTOR {selectedLevelIndex + 1}";
                string locText = $"{world.Name.ToUpper()}  -  {sectorText}";

                // The box always covers the full text (plus padding), but never runs past the viewport
                float textW = Ui.Measure(locText, 20, Ui.Body).X;
                float tagW = Math.Min(Math.Max(270f, textW + 28f), inner.Width - 32f);
                var locTag = new Rectangle(inner.X + 16, inner.Y + 16, tagW, 32);
                Raylib.DrawRectangleRounded(locTag, 0.4f, 8, Theme.WithAlpha(new Color(12, 14, 24, 210), tagAlpha));
                Ui.Text(locText, locTag.X + 14, locTag.Y + 6, 20, Theme.WithAlpha(Theme.TextDim, tagAlpha), Ui.Body);
            }

            // 4. Auto-Playing Speech Bubble Overlay
            if (banterTransition > 0.01f && lines.Length > 0)
            {
                var line = lines[Math.Clamp(banterLineIndex, 0, lines.Length - 1)];
                bool leftSpeaking = line.Speaker.Equals(leftChar, StringComparison.OrdinalIgnoreCase);
                Color speakerCol = leftSpeaking ? new Color(80, 210, 255, 255) : new Color(255, 110, 210, 255);

                float slideUp = (1f - banterTransition) * 40f;
                var bubble = new Rectangle(inner.X + 18, inner.Y + inner.Height - 122 + slideUp, inner.Width - 36, 106);

                float tailX = leftSpeaking ? inner.X + 145 : inner.X + inner.Width - 145;
                Vector2 t1 = new(tailX - 14, bubble.Y + 2), t2 = new(tailX + 14, bubble.Y + 2);
                Vector2 tTip = new(tailX + (leftSpeaking ? -10 : 10), bubble.Y - 18);
                Raylib.DrawTriangle(t1, t2, tTip, Theme.WithAlpha(speakerCol, banterTransition));

                Raylib.DrawRectangleRounded(bubble, 0.18f, 10, Theme.WithAlpha(new Color(14, 16, 28, 242), banterTransition));
                Raylib.DrawRectangleRoundedLinesEx(bubble, 0.18f, 10, 2.5f, Theme.WithAlpha(speakerCol, banterTransition));

                Ui.Text(line.Speaker.ToUpper(), bubble.X + 18, bubble.Y + 10, 22, Theme.WithAlpha(speakerCol, banterTransition));

                for (int i = 0; i < lines.Length; i++)
                {
                    var dotPos = new Vector2(bubble.X + bubble.Width - 22 - (lines.Length - 1 - i) * 14, bubble.Y + 20);
                    bool current = i == banterLineIndex;
                    Raylib.DrawCircleV(dotPos, current ? 4.5f : 3f, Theme.WithAlpha(current ? speakerCol : Theme.TextFaint, banterTransition));
                }

                int visibleChars = Math.Min(line.Text.Length, (int)(banterLineTimer * 42f));
                var wrapped = Wrap(line.Text, bubble.Width - 36, 22, Ui.Body);
                int rem = visibleChars;
                float ty = bubble.Y + 38;
                foreach (var row in wrapped)
                {
                    if (rem <= 0) break;
                    string part = row[..Math.Min(row.Length, rem)];
                    rem -= row.Length + 1;
                    Ui.Text(part, bubble.X + 18, ty, 22, Theme.WithAlpha(Theme.Text, banterTransition), Ui.Body);
                    ty += 25;
                }

                float totalTime = line.Text.Length / 42f + 2.4f;
                float progress = Math.Clamp(banterLineTimer / totalTime, 0f, 1f);
                Raylib.DrawRectangleRounded(new Rectangle(bubble.X + 14, bubble.Y + bubble.Height - 7, (bubble.Width - 28) * progress, 3),
                    1f, 4, Theme.WithAlpha(speakerCol, 0.7f * banterTransition));
            }

            Raylib.EndScissorMode();

            // 5. The "..." Banter Button (only shown if the level JSON actually has Banter lines)
            if (hasBanter)
            {
                string seenKey = "banter:" + GetBaseLevelPath(selectedLevelPath);
                bool isNew = !CutsceneSeen(seenKey);
                var btnRect = new Rectangle(box.X + box.Width - 62, box.Y + 16, 46, 40);
                Vector2 btnCenter = new(btnRect.X + btnRect.Width / 2f, btnRect.Y + btnRect.Height / 2f);
                bool hover = Raylib.CheckCollisionPointRec(Raylib.GetMousePosition(), btnRect);

                if (isNew && !banterPlaying)
                {
                    float pulseR = 26f + Ui.BeatPulse * 8f;
                    Raylib.DrawCircleV(btnCenter, pulseR, Theme.WithAlpha(Theme.Gold, 0.22f));
                    
                    var newBadge = new Rectangle(btnRect.X - 54, btnRect.Y + 8, 48, 24);
                    Raylib.DrawRectangleRounded(newBadge, 0.5f, 6, Theme.Gold);
                    Ui.TextCentered("NEW", newBadge.X + 24, newBadge.Y + 3, 18, Theme.Background, Ui.Body);
                }

                Color fill = banterPlaying ? Theme.Accent : hover ? Theme.AccentSoft : new Color(24, 28, 44, 235);
                Color border = isNew && !banterPlaying ? Theme.Gold : Theme.Accent;

                Raylib.DrawRectangleRounded(btnRect, 0.4f, 8, fill);
                Raylib.DrawRectangleRoundedLinesEx(btnRect, 0.4f, 8, 2f, hover ? Color.White : border);

                for (int d = -1; d <= 1; d++)
                {
                    float bounce = banterPlaying ? MathF.Sin(time * 8f - d * 1.2f) * 2.5f : 0f;
                    Color dotCol = isNew && !banterPlaying && !hover ? Theme.Gold : Color.White;
                    Raylib.DrawCircleV(new Vector2(btnCenter.X + d * 9f, btnCenter.Y + bounce), 3f, dotCol);
                }

                if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left))
                {
                    Raylib.PlaySound(sfxButtonRegular);
                    if (isNew)
                    {
                        storyProgress.Seen.Add(seenKey);
                        SaveStoryProgress();
                    }
                    banterPlaying = !banterPlaying;
                    banterLineIndex = 0;
                    banterLineTimer = 0f;
                }
            }
        }

        static void DrawViewportCharacter(string charName, bool isLeft, string activeSpeaker, Rectangle inner, float groundY, float time)
        {
            bool talking = banterPlaying && activeSpeaker.Equals(charName, StringComparison.OrdinalIgnoreCase);

            // In journey mode (banterTransition == 0), they walk together toward the right.
            // In banter mode (banterTransition == 1), they spread out to the left/right edges and face each other.
            float walkX = isLeft ? inner.X + inner.Width * 0.48f : inner.X + inner.Width * 0.34f;
            float talkX = isLeft ? inner.X + 135f : inner.X + inner.Width - 135f;
            float cx = walkX + (talkX - walkX) * banterTransition;

            float talkBob = talking ? MathF.Abs(MathF.Sin(time * 9f)) * 6f : 0f;
            float scaleBoost = talking ? 1.06f : 1f;
            float dim = !banterPlaying || talking ? 1f : 0.55f;
            Color tint = new((byte)(255 * dim), (byte)(255 * dim), (byte)(255 * dim), (byte)255);

            // Flip the right-side character horizontally during banter so they look at the left character
            bool flipHorizontal = !isLeft && banterTransition > 0.5f;

            // 1. Try to load a dedicated, high-res static sprite first (e.g., "Elyra_banter.png")
            Texture2D tex = GetTexture(charName + "_banter", false);
            bool isCustomBanterSprite = tex.Id != 0;

            // 2. Fall back to the combat spritesheet if no custom banter art exists
            if (!isCustomBanterSprite)
            {
                tex = GetTexture(charName, false);
                if (tex.Id == 0 && charName.Equals("Tehilo", StringComparison.OrdinalIgnoreCase)) tex = GetTexture("TehiloKai", false);
            }

            if (tex.Id != 0)
            {
                if (isCustomBanterSprite)
                {
                    // Draw the custom non-animated sprite (Visual Novel style)
                    // We scale it based on height so different sized character art always aligns on the ground
                    float scale = (200f / tex.Height) * scaleBoost; 
                    float dw = tex.Width * scale, dh = tex.Height * scale;
                    
                    var source = new Rectangle(0, 0, flipHorizontal ? -tex.Width : tex.Width, tex.Height);
                    var dest = new Rectangle(cx - dw / 2f, groundY - dh - talkBob, dw, dh);
                    
                    Raylib.DrawTexturePro(tex, source, dest, Vector2.Zero, 0f, tint);
                }
                else
                {
                    // Draw the animated combat spritesheet fallback (10x2 grid)
                    float frameW = 654f, frameH = 675f;
                    int frame = banterTransition > 0.8f
                        ? (talking ? (((int)(time * 6f) % 4) + 4) % 4 : 0)
                        : (((int)(time * 12f + (isLeft ? 0 : 5)) % 10) + 10) % 10;

                    var source = new Rectangle(frame * frameW, 0, flipHorizontal ? -frameW : frameW, frameH);
                    float scale = (135f / frameH) * scaleBoost;
                    float dw = frameW * scale, dh = frameH * scale;
                    var dest = new Rectangle(cx - dw / 2f, groundY - dh - talkBob + 6f, dw, dh);

                    Raylib.DrawTexturePro(tex, source, dest, Vector2.Zero, 0f, tint);
                }
            }
            else
            {
                // Fallback box if absolutely no images are loaded
                float w = 36f * scaleBoost, h = 64f * scaleBoost;
                Color fallbackCol = isLeft ? Color.SkyBlue : new Color(255, 100, 200, 255);
                Raylib.DrawRectangleRounded(new Rectangle(cx - w / 2f, groundY - h - talkBob, w, h), 0.2f, 6,
                    new Color((byte)(fallbackCol.R * dim), (byte)(fallbackCol.G * dim), (byte)(fallbackCol.B * dim), (byte)255));
            }
        }

        // =====================================================================
        //  Results
        // =====================================================================
        static string resultRank = "F";
        static float resultAccuracy;
        static bool resultNewBest, resultFailed;

        static string RankFor(float accuracy) =>
            accuracy >= 95 ? "S" : accuracy >= 85 ? "A" : accuracy >= 75 ? "B" : accuracy >= 60 ? "C" : accuracy >= 50 ? "D" : "F";

        static Color RankColor(string rank) => rank switch
        {
            "S" => Theme.Gold, "A" => Theme.Good, "B" => Theme.Perfect, "C" => Theme.Okay, "D" => new Color(200, 140, 100, 255), _ => Theme.Miss
        };

        static void FinishLevel(bool failed)
        {
            resultFailed = failed;
            resultAccuracy = Accuracy;
            resultRank = failed ? "F" : RankFor(resultAccuracy);
            resultNewBest = false;
            resultClearedRecommendation = false;

            if (isPracticeRun)
            {
                CompletePracticeRun(resultAccuracy);
            }
            else
            {
                CompleteStoryRun(failed);
                if (!failed && !autoplay && !string.IsNullOrEmpty(currentMidiPath))
                {
                    if (!bestScores.TryGetValue(currentMidiPath, out var best) || score > best.Score)
                    {
                        bestScores[currentMidiPath] = new BestScore { Score = score, Accuracy = resultAccuracy, Rank = resultRank, MaxCombo = maxCombo };
                        resultNewBest = true;
                        SaveScores();
                    }
                }
            }
            SetState(GameState.EndScreen);
        }

        static void DrawEndScreen(float dt)
        {
            DrawMenuBackdrop(dt);
            int cx = screenWidth / 2, cy = screenHeight / 2;
            string song = isPracticeRun
                ? $"{activePracticeSkill.Name}  •  {activePracticeBpm} BPM"
                : (level.Config.SongName ?? Path.GetFileNameWithoutExtension(currentMidiPath));
            DrawScreenTitle(isPracticeRun ? "DRILL COMPLETE" : "RESULTS", song);

            // Rank disc
            var rc = new Vector2(cx - 330, cy + 10);
            float pop = Ease.OutBack((stateTime - 0.6f) * 2.2f);
            Color rankCol = RankColor(resultRank);
            float discR = 190 * Math.Max(0, pop) + Ui.BeatPulse * 6;
            if (discR > 1)
            {
                Raylib.DrawCircleV(rc, discR + 16, Theme.WithAlpha(rankCol, 0.25f));
                Raylib.DrawCircleV(rc, discR, Theme.WithAlpha(rankCol, 0.95f));
                Raylib.DrawCircleV(rc, discR - 12, new Color(30, 30, 45, 255));
                Ui.TextPop(resultRank, rc, 240, Math.Max(0, pop), 0, rankCol);
            }
            if (stateTime > 0.6f && stateTime - dt <= 0.6f) { Fx.Burst(rc, rankCol, 60, 900, 10, 0.9f); Fx.Ring(rc, rankCol, 120, 420, 0.6f, 14); }

            // Stats panel
            var panel = new Rectangle(cx - 60, cy - 250, 640, 500);
            Ui.Panel(panel);
            float count = Ease.OutCubic(stateTime / 1.2f);
            float x = panel.X + 44, y = panel.Y + 36;
            Ui.Text("SCORE", x, y, 26, Theme.TextFaint);
            Ui.Text($"{(int)(score * count):N0}", x, y + 28, 76, Theme.Text);
            if ((resultClearedRecommendation || resultNewBest) && stateTime > 1.2f)
            {
                float b = 1 + 0.08f * Ui.BeatPulse;
                string badge = resultClearedRecommendation ? "CLEARED!" : "NEW BEST!";
                Ui.TextPop(badge, new Vector2(panel.X + panel.Width - 130, y + 66), 30, b, -6, Theme.Gold);
            }

            Ui.Text("ACCURACY", x, y + 130, 24, Theme.TextFaint);
            Ui.Text($"{resultAccuracy * count:0.00}%", x, y + 156, 46, Theme.Text);
            Ui.Text("MAX COMBO", x + 300, y + 130, 24, Theme.TextFaint);
            Ui.Text($"{(int)(maxCombo * count)}x", x + 300, y + 156, 46, Theme.Text);

            string[] labels = { "PERFECT", "GOOD", "OKAY", "MISS" };
            for (int i = 0; i < 4; i++)
            {
                float rx = x + (i % 2) * 300, ry = y + 240 + (i / 2) * 64;
                Color c = Theme.For((Judgement)i);
                Raylib.DrawRectangleRounded(new Rectangle(rx, ry + 6, 10, 38), 0.5f, 6, c);
                Ui.Text(labels[i], rx + 24, ry + 4, 24, Theme.TextDim, Ui.Body);
                Ui.Text($"{(int)(judgeCounts[i] * count)}", rx + 24, ry + 26, 30, c);
            }
            if (resultFailed) Ui.Text("FAILED", x, y + 380, 34, Theme.Miss);

            if (isPracticeRun)
            {
                if (Ui.Button(new Rectangle(panel.X, panel.Y + panel.Height + 30, 300, 68), "New Drill") || Raylib.IsKeyPressed(KeyboardKey.Enter))
                    BeginTransition(() => { StartPracticeDrill(activePracticeSkill, activePracticeBpm, activePracticeBars, practiceRandomKey); SetState(GameState.Playing); });

                bool canSpeedUp = activePracticeBpm < activePracticeSkill.MaxBpm;
                string speedLabel = resultAccuracy >= 85f ? "Speed Up (+10 BPM) ★" : "Speed Up (+10 BPM)";
                if (Ui.Button(new Rectangle(panel.X + 340, panel.Y + panel.Height + 30, 300, 68), speedLabel, canSpeedUp, 24, "end_speed_up"))
                {
                    int nextBpm = Math.Min(activePracticeSkill.MaxBpm, activePracticeBpm + 10);
                    practiceSelectedBpm = nextBpm;
                    BeginTransition(() => { StartPracticeDrill(activePracticeSkill, nextBpm, activePracticeBars, practiceRandomKey); SetState(GameState.Playing); });
                }

                bool hasStoryReturn = !string.IsNullOrEmpty(practiceReturnStoryPath);
                float prBtnW = hasStoryReturn ? 300 : 640;
                if (Ui.Button(new Rectangle(panel.X, panel.Y + panel.Height + 112, prBtnW, 62), "Practice Mode", true, 26, "end_practice_room") || BackPressed())
                    BeginTransition(() => SetState(GameState.PracticeRoom));

                if (hasStoryReturn &&
                    Ui.Button(new Rectangle(panel.X + 340, panel.Y + panel.Height + 112, 300, 62), "Back to Story Level", true, 24, "end_story_return"))
                {
                    string storyPath = practiceReturnStoryPath!;
                    practiceReturnStoryPath = null;
                    BeginTransition(() => { StartLevel(storyPath); SetState(GameState.Playing); });
                }
                if (isPracticeRun && practiceBackingMode == PracticeBackingMode.Groove && activeArrangement != null)
                    {
                        float fx = cx - 520, fy = cy + 235;
                        string tuneInfo = $"{activeArrangement.Groove.Name}  •  {activeArrangement.Progression.Name}  •  {activeArrangement.Palette.Name}";
                        Ui.TextCentered(Ui.Fit(tuneInfo, 420, 20, Ui.Body), cx - 330, fy - 30, 20, Theme.TextDim, Ui.Body);

                        string likeText = practiceRatingThisRun == 1 ? "LIKED (+)" : "Like Tune (+)";
                        string skipText = practiceRatingThisRun == -1 ? "PUNISHED (-)" : "Dislike (-)";
                        if (Ui.Button(new Rectangle(fx, fy, 185, 52), likeText, practiceRatingThisRun == 0, 22, "rate_like"))
                            RateActiveArrangement(+1);
                        if (Ui.Button(new Rectangle(fx + 195, fy, 185, 52), skipText, practiceRatingThisRun == 0, 22, "rate_dislike"))
                            RateActiveArrangement(-1);
                    }
            }
            else
            {
                if (Ui.Button(new Rectangle(panel.X, panel.Y + panel.Height + 36, 300, 70), "Replay") || Raylib.IsKeyPressed(KeyboardKey.Enter))
                    BeginTransition(() => { StartLevel(currentMidiPath); SetState(GameState.Playing); });
                if (Ui.Button(new Rectangle(panel.X + 340, panel.Y + panel.Height + 36, 300, 70), "Back to Map") || BackPressed())
                {
                    if (!resultFailed)
                    {
                        var (w, idx) = CurrentStoryTarget();
                        GoWithStory(() => SetState(GameState.LevelList), LevelOutroStoryIds(w, idx));
                    }
                    else
                    {
                        BeginTransition(() => SetState(GameState.LevelList));
                    }
                }

                if ((resultFailed || resultAccuracy < 90f) && lastRunRecommendedSkill.HasValue)
                {
                    var rec = lastRunRecommendedSkill.Value;
                    string recBtn = Ui.Fit($"Practice: {rec.Name}  ({lastRunSuggestedBpm} BPM)", 600, 26);
                    if (Ui.Button(new Rectangle(panel.X, panel.Y + panel.Height + 122, 640, 62), recBtn, true, 26, "end_practice_rec"))
                    {
                        practiceReturnStoryPath = currentMidiPath;
                        JumpToPracticeSkill(rec, lastRunSuggestedBpm);
                        BeginTransition(() => SetState(GameState.PracticeRoom));
                    }
                }
            }

            Fx.Update(dt);
            Fx.Draw();
            DrawFooter(MidiInput.Status, "Enter replay   Esc back");
        }

        // =====================================================================
        //  Scores
        // =====================================================================
        static string SavePath(string fileName)
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zimra");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, fileName);
        }

        static void WriteFileAtomic(string path, string content)
        {
            string temp = path + ".tmp";
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }

        static void LoadScores()
        {
            try
            {
                string path = SavePath(ScoresFile);
                if (!File.Exists(path) && File.Exists(ScoresFile)) path = ScoresFile; // migrate old local save
                if (File.Exists(path))
                    bestScores = JsonSerializer.Deserialize<Dictionary<string, BestScore>>(File.ReadAllText(path)) ?? new();
            }
            catch (Exception ex) { Console.WriteLine("[Scores] Could not read scores: " + ex.Message); }
        }

        static void SaveScores()
        {
            try { WriteFileAtomic(SavePath(ScoresFile), JsonSerializer.Serialize(bestScores, new JsonSerializerOptions { WriteIndented = true })); }
            catch (Exception ex) { Console.WriteLine("[Scores] Could not save scores: " + ex.Message); }
        }

        // =====================================================================
        //  Transition: a red and navy diagonal wipe
        // =====================================================================
        static void BeginTransition(Action action)
        {
            if (isTransitioning) return;
            Raylib.PlaySound(sfxButtonTransition);
            isTransitioning = true;
            transitionProgress = 0f;
            pendingTransitionAction = action;
        }

        static void DrawTransition(float dt)
        {
            if (!isTransitioning) return;
            const float speed = 3.6f;
            transitionProgress += dt * speed;

            if (pendingTransitionAction != null && transitionProgress >= 1f)
            {
                var action = pendingTransitionAction;
                pendingTransitionAction = null;
                action();
                skipNextDt = true;
                transitionProgress = 1f;
            }
            if (transitionProgress >= 2f) { isTransitioning = false; return; }

            float skew = screenHeight * 0.35f;
            float total = screenWidth + skew * 2;
            // 0..1 covers from the left, 1..2 uncovers to the right
            float p = transitionProgress;
            float lead = Ease.InOutCubic(Math.Min(p, 1f)) * total - skew;
            float tail = p > 1f ? Ease.InOutCubic(p - 1f) * total - skew : -skew * 2;

            void Band(float from, float to, Color c)
            {
                if (to <= from) return;
                Ui.Quad(new Vector2(from + skew, 0), new Vector2(to + skew, 0), new Vector2(to, screenHeight), new Vector2(from, screenHeight), c);
            }
            Band(tail - skew, lead + 40, Theme.Accent);
            Band(tail - skew, lead - 10, new Color(18, 20, 32, 255));
        }

        // =====================================================================
        //  MIDI keyboard input (listens to every connected device)
        // =====================================================================
        static class MidiInput
        {
            static readonly List<InputDevice> devices = new();
            public static readonly ConcurrentQueue<(int pitch, bool pressed)> Queue = new();
            public static string Status { get; private set; } = "MIDI: not started";
            public static bool HasDevice => devices.Count > 0;

            public static void Start()
            {
                try
                {
                    foreach (var device in InputDevice.GetAll())
                    {
                        try
                        {
                            device.EventReceived += OnEvent;
                            device.StartEventsListening();
                            devices.Add(device);
                            Console.WriteLine($"[MIDI] Listening to {device.Name}");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[MIDI] Could not open {device.Name}: {ex.Message}");
                            device.Dispose();
                        }
                    }
                    Status = devices.Count == 0
                        ? "MIDI: no keyboard found, using laptop keys"
                        : "MIDI: " + string.Join(", ", devices.Select(d => d.Name));
                }
                catch (Exception ex)
                {
                    // Happens on systems DryWetMidi doesn't support; the game still works with the laptop keyboard.
                    Status = "MIDI: unavailable, using laptop keys";
                    Console.WriteLine("[MIDI] " + ex.Message);
                }
            }

            static void OnEvent(object? sender, MidiEventReceivedEventArgs e)
            {
                if (Queue.Count >= 4096) return;
                if (e.Event is NoteOnEvent on) Queue.Enqueue((on.NoteNumber, on.Velocity > 0));
                else if (e.Event is NoteOffEvent off) Queue.Enqueue((off.NoteNumber, false));
            }

            public static void Stop()
            {
                foreach (var d in devices)
                {
                    try { d.EventReceived -= OnEvent; d.StopEventsListening(); } catch { }
                    d.Dispose();
                }
                devices.Clear();
            }

            public static void Restart() { Stop(); Start(); }
        }
    }
}
