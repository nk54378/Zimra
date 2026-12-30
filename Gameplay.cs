using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Raylib_cs;

namespace RhythmGameUI
{
    /// <summary>Everything that happens while a level is playing.</summary>
    partial class Program
    {
        // ---------------- Level data ----------------
        static Chart chart = new();
        static LevelData level = new();
        static string currentMidiPath = "", currentJsonPath = "", loadedChartPath = "";
        static float levelTimer, levelEndTime;

        // ---------------- Layout ----------------
        const int BaseHitZoneX = 220;
        const int StepSpacing = 16;
        const float BasePixelsPerBeat = 250f;
        /// <summary>
        /// Distance per crotchet. The stave always scrolls a fixed distance per beat (so faster music scrolls faster);
        /// the player's Note Spacing setting scales that distance: lower = notes closer together and slower,
        /// higher = further apart and faster.
        /// </summary>
        static float PixelsPerBeat => BasePixelsPerBeat * noteSpacing;
        static float noteSpacing = 1f;
        const float MinNoteSpacing = 0.6f, MaxNoteSpacing = 1.6f;
        const string SettingsFile = "settings.json";

        static void LoadSettings()
        {
            try
            {
                string path = SavePath(SettingsFile);
                if (!File.Exists(path)) return;
                var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path));
                float? sp = (float?)node?["NoteSpacing"];
                if (sp.HasValue) noteSpacing = Math.Clamp(sp.Value, MinNoteSpacing, MaxNoteSpacing);
            }
            catch (Exception ex) { Console.WriteLine("[Settings] " + ex.Message); }
        }

        static void SaveSettings()
        {
            try
            {
                var o = new System.Text.Json.Nodes.JsonObject { ["NoteSpacing"] = MathF.Round(noteSpacing * 100f) / 100f };
                WriteFileAtomic(SavePath(SettingsFile), o.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { Console.WriteLine("[Settings] " + ex.Message); }
        }
        const float EnemySpeedMultiplier = 1.5f;
        const float NoteScale = 0.7f, RestScale = 0.8f, ClefScale = 0.35f, AccScale = 0.6f;
        static int hitZoneX = BaseHitZoneX;
        static float centerStaffY, trebleY, bassY, floorY;

        // ---------------- Timing windows (seconds) ----------------
        static float windowMultiplier = 1f;
        static float HitWindow => 0.25f * windowMultiplier;
        static float PerfectWindow => 0.05f * windowMultiplier;
        static float GoodWindow => 0.12f * windowMultiplier;

        // ---------------- Score & health ----------------
        static int score, combo, maxCombo;
        static readonly int[] judgeCounts = new int[4];
        static float accuracySum, accuracyCount;
        static float displayScore;
        static float health = 100f, displayHealth = 100f;
        const float MaxHealth = 100f;
        static bool isGameOver, isPaused, autoplay;
        static float overlayAlpha;

        static float Accuracy => accuracyCount > 0 ? accuracySum / accuracyCount * 100f : 100f;

        // ---------------- Staff state ----------------
        static bool bassClefTarget;
        static float bassClefTransition;
        static ColorTracker bgColor = new(Color.DarkGray), staveColor = new(Color.White), noteColor = new(Color.White), floorColor = new(Color.White);
        static Texture2D currentBackground, currentFloor;
        static bool staveBackdropTarget; 
        static float staveBackdropTransition;
        static bool lowNoteGuideTarget;
        static float lowNoteGuideTransition;
        static bool highNoteGuideTarget;            // mirror of the low-note guide for notes high above the treble stave
        static float highNoteGuideTransition;
        /// <summary>Set while the editor fast-forwards to a time, so replayed events don't fire shakes and bursts.</summary>
        static bool replayingEvents;
        static bool keyHintsTarget = true;          // key-signature accidental hints (Stave tool > Key Hints)
        static float keyHintsTransition = 1f;
        static bool beatPulseEnabled = true;

        struct LowNoteSpan
        {
            public int FirstIdx, LastIdx;
            public MusicSymbol FirstSymbol, EndSymbol;
            public int MinTrebleStep;  // highest note in any chord during the span (for vertical clearance)
            public int MaxTrebleStep;  // lowest note in any chord during the span (for 8va clearance)
        }
        static readonly List<LowNoteSpan> lowNoteSpans = new();
        static readonly List<LowNoteSpan> highNoteSpans = new();

        /// <summary>Treble notes below middle C get the low guide (shown an octave up).</summary>
        static bool IsLowGuideNote(MusicSymbol s) => s.IsPlayable && !s.OnBassStaff && s.TrebleStep > 10;
        /// <summary>Treble notes above the first ledger line (B5 and up) get the high guide (shown an octave down).</summary>
        static bool IsHighGuideNote(MusicSymbol s) => s.IsPlayable && !s.OnBassStaff && s.TrebleStep < -2;

        static void RebuildLowNoteSpans()
        {
            RebuildGuideSpans(lowNoteSpans, IsLowGuideNote);
            RebuildGuideSpans(highNoteSpans, IsHighGuideNote);
        }

        /// <summary>
        /// Groups consecutive playable guide notes into 8vb/8va bracket spans. Breaks on intervening normal-register
        /// notes or rests > 2 beats.
        /// </summary>
        static void RebuildGuideSpans(List<LowNoteSpan> spans, Func<MusicSymbol, bool> isGuideNote)
        {
            spans.Clear();
            var syms = chart.Symbols;

            bool open = false;
            int openFirstIdx = 0, openLastIdx = 0, openOnsets = 0, openMinStep = 99, openMaxStep = -99;
            float openLastEndTime = 0f;
            MusicSymbol? openFirstSym = null, openEndSym = null;

            void Flush()
            {
                if (open && openOnsets >= 2 && openFirstSym != null && openEndSym != null)
                {
                    spans.Add(new LowNoteSpan
                    {
                        FirstIdx = openFirstIdx,
                        LastIdx = openLastIdx,
                        FirstSymbol = openFirstSym,
                        EndSymbol = openEndSym,
                        MinTrebleStep = openMinStep,
                        MaxTrebleStep = openMaxStep
                    });
                }
                open = false;
                openOnsets = 0;
            }

            int i = 0;
            while (i < syms.Count)
            {
                if (!syms[i].IsPlayable) { i++; continue; }

                // Collect all simultaneous playable notes at this onset (within 20ms)
                float onsetTime = syms[i].TimeSeconds;
                int j = i;
                bool hasLow = false;
                int onsetFirstLowIdx = -1, onsetLastLowIdx = -1, onsetMinStep = 99, onsetMaxStep = -99;
                float onsetEndTime = onsetTime;
                MusicSymbol? onsetFirstSym = null, onsetEndSym = null;

                while (j < syms.Count && syms[j].TimeSeconds - onsetTime <= 0.02f)
                {
                    var s = syms[j];
                    if (s.IsPlayable)
                    {
                        if (s.TrebleStep < onsetMinStep) onsetMinStep = s.TrebleStep;
                        if (s.TrebleStep > onsetMaxStep) onsetMaxStep = s.TrebleStep;
                        if (isGuideNote(s))
                        {
                            hasLow = true;
                            if (onsetFirstLowIdx == -1) { onsetFirstLowIdx = j; onsetFirstSym = s; }
                            onsetLastLowIdx = j;

                            var tail = s.TiedTails.Count > 0 ? s.TiedTails[^1] : s;
                            float endT = tail.TimeSeconds + tail.DurationSeconds;
                            if (endT >= onsetEndTime) { onsetEndTime = endT; onsetEndSym = tail; }
                        }
                    }
                    j++;
                }

                if (!hasLow)
                {
                    Flush();
                }
                else
                {
                    float maxGap = chart.SecondsPerBeat(openLastEndTime) * 2.05f;
                    if (open && onsetTime - openLastEndTime > maxGap)
                        Flush();

                    if (!open)
                    {
                        open = true;
                        openFirstIdx = onsetFirstLowIdx;
                        openLastIdx = onsetLastLowIdx;
                        openFirstSym = onsetFirstSym;
                        openEndSym = onsetEndSym;
                        openMinStep = onsetMinStep;
                        openMaxStep = onsetMaxStep;
                        openLastEndTime = onsetEndTime;
                        openOnsets = 1;
                    }
                    else
                    {
                        openLastIdx = onsetLastLowIdx;
                        if (onsetEndTime >= openLastEndTime)
                        {
                            openLastEndTime = onsetEndTime;
                            openEndSym = onsetEndSym;
                        }
                        if (onsetMinStep < openMinStep) openMinStep = onsetMinStep;
                        if (onsetMaxStep > openMaxStep) openMaxStep = onsetMaxStep;
                        openOnsets++;
                    }
                }

                i = j;
            }

            Flush();
        }

        /// <summary>Whether automatic beat pulses are enabled at time t according to ToggleBeatPulse events.</summary>
        static bool BeatPulseOnAt(float t)
        {
            bool on = true;
            foreach (var e in level.Events) // sorted by time
            {
                if (e.Data.TimeSeconds > t + 0.01f) break;
                if (!EventAppliesToCurrentDifficulty(e.Data)) continue;
                if (e.Data.EventType == "ToggleBeatPulse") on = e.Data.ToggleState ?? true;
            }
            return on;
        }

        // Pattern-mode beat pulses used to re-parse the pattern string (Split + List + ToArray) every frame.
        static readonly float[] DefaultRhythmPattern = { 1f, 2f, 3f, 4f };
        static readonly Dictionary<string, float[]> rhythmPatternCache = new();
        static float[] ParseRhythmPattern(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return DefaultRhythmPattern;
            if (rhythmPatternCache.TryGetValue(raw, out var cached)) return cached;
            var parsed = ParseRhythmPatternUncached(raw);
            rhythmPatternCache[raw] = parsed;
            return parsed;
        }

        static float[] ParseRhythmPatternUncached(string raw)
        {
            var list = new List<float>();
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (float.TryParse(part.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float b) && b >= 1f)
                {
                    list.Add(b);
                }
            }
            if (list.Count == 0) return new[] { 1f, 2f, 3f, 4f };
            list.Sort();
            return list.ToArray();
        }

        static float ComputeGameBeatPulse(float t)
        {
            string mode = "Default";
            string? patternRaw = null;
            float strength = 1f;
            float manualPulse = 0f;
            double curBeat = chart.BeatPosition(t);

            foreach (var ge in level.Events) // sorted by TimeSeconds
            {
                var e = ge.Data;
                if (e.TimeSeconds > t + 0.005f) break;
                if (!EventAppliesToCurrentDifficulty(e)) continue;

                if (e.EventType == "SetRhythm")
                {
                    mode = e.RhythmMode ?? "Default";
                    patternRaw = e.RhythmPattern;
                    strength = Math.Clamp(e.PulseStrength ?? 1f, 0f, 2.5f);
                }
                else if (e.EventType == "ToggleBeatPulse")
                {
                    mode = (e.ToggleState ?? true) ? "Default" : "Off";
                }
                else if (e.EventType == "ManualPulse")
                {
                    double evBeat = chart.BeatPosition(e.TimeSeconds);
                    double elapsedBeats = curBeat - evBeat;
                    if (elapsedBeats >= 0.0 && elapsedBeats < 1.0)
                    {
                        float p = MathF.Pow(1f - (float)elapsedBeats, 3f) * Math.Clamp(e.PulseStrength ?? 1f, 0f, 2.5f);
                        manualPulse = Math.Max(manualPulse, p);
                    }
                }
            }

            float autoPulse = 0f;
            if (mode == "Default")
            {
                autoPulse = BeatPulseAt(t) * strength;
            }
            else if (mode == "Pattern")
            {
                float[] pattern = ParseRhythmPattern(patternRaw);
                int tsNum = Math.Max(1, chart.TimeSigNum);
                // 1-based beat within the current bar (1.0 .. tsNum + 0.999)
                double barBeat = ((curBeat % tsNum) + tsNum) % tsNum + 1.0;

                // Find the most recent pattern hit at or before barBeat (wrapping to the previous bar if needed)
                double dist = 999.0;
                foreach (float hit in pattern)
                {
                    if (hit > tsNum + 0.99f) continue;
                    double d = barBeat >= hit ? (barBeat - hit) : (barBeat + tsNum - hit);
                    if (d < dist) dist = d;
                }

                if (dist < 1.0)
                    autoPulse = MathF.Pow(1f - (float)dist, 3f) * strength;
            }

            return Math.Clamp(Math.Max(autoPulse, manualPulse), 0f, 1.5f);
        }

        // ---------------- Motion Blur ----------------
        static FloatTracker motionBlur = new(0f);
        static RenderTexture2D mainTarget, blurTarget, fxPing, fxPong;
        static Shader motionBlurShader;
        static int mbSpreadLoc;

        const string MotionBlurShaderCode = @"
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;

        // How far (in UV space) to smear between the previous frame and this frame
        uniform vec2 spread;

        const int SAMPLES = 16; // Increase to 24 or 32 for an even silkier trail

        void main()
        {
            vec4 sum = vec4(0.0);
            for (int i = 0; i < SAMPLES; i++)
            {
                float t = float(i) / float(SAMPLES - 1);
                sum += texture(texture0, fragTexCoord + spread * t);
            }
            finalColor = (sum / float(SAMPLES)) * fragColor;
        }";

        // ---------------- God Rays ----------------
        static FloatTracker godRays = new(0f);
        static FloatTracker godRayAngle = new(0f);
        static Shader godRaysShader;
        static int lightPosLoc, intensityLoc;

        const string GodRayShaderCode = @"
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;
        
        uniform vec2 lightPos;
        uniform float intensity;

        const int SAMPLES = 48;
        const float DECAY = 0.925;
        const float WEIGHT = 0.062;

        void main()
        {
            vec2 deltaTextCoord = fragTexCoord - lightPos;
            deltaTextCoord *= 1.0 / float(SAMPLES) * intensity;
            
            vec4 baseColor = texture(texture0, fragTexCoord);
            vec3 rays = vec3(0.0);
            vec2 currentCoord = fragTexCoord;
            float illuminationDecay = 1.0;
            
            for(int i = 0; i < SAMPLES; i++)
            {
                currentCoord -= deltaTextCoord;
                vec3 sampleCol = texture(texture0, currentCoord).rgb;
                rays += sampleCol * illuminationDecay * WEIGHT;
                illuminationDecay *= DECAY;
            }

            // Smooth 0 -> 1 fade so intensity = 0 returns seamlessly to normal brightness
            float fade = smoothstep(0.0, 0.25, intensity);
            float exposure = fade * (0.9 + 0.35 * clamp(intensity, 0.0, 2.0));

            // Directional light wash from lightPos so dark backgrounds also brighten
            float lightDist = length(fragTexCoord - lightPos);
            float wash = clamp(1.25 - lightDist * 0.75, 0.0, 1.0);
            vec3 bloom = vec3(wash * wash * 0.22) * exposure;

            // Lift alpha smoothly while active so translucent layers in mainTarget don't dull the rays
            float outAlpha = mix(baseColor.a, 1.0, fade);
            finalColor = vec4(baseColor.rgb + rays * exposure + bloom, outAlpha) * fragColor;
        }";

        // --- NEW: CHROMATIC ABERRATION ---
        static FloatTracker chromatic = new(0f);
        static Shader chromShader;
        static int chromIntensityLoc;

        const string ChromaticShaderCode = @"
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;
        
        uniform float intensity;

        void main()
        {
            // How far the red and blue channels will pull apart
            float split = intensity * 0.015;
            
            vec4 colorLeft = texture(texture0, fragTexCoord - vec2(split, 0.0));
            vec4 colorCenter = texture(texture0, fragTexCoord);
            vec4 colorRight = texture(texture0, fragTexCoord + vec2(split, 0.0));
            
            finalColor = vec4(colorLeft.r, colorCenter.g, colorRight.b, colorCenter.a) * fragColor;
        }";

        // --- NEW: PIXELATION ---
        static FloatTracker pixelation = new(0f);
        static Shader pixelShader;
        static int pixelRenderSizeLoc, pixelIntensityLoc;

        const string PixelShaderCode = @"
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;
        
        uniform vec2 renderSize;
        uniform float intensity;

        void main()
        {
            // Map 0.0-1.0 intensity to a block size between 1 and 64 pixels
            float pSize = max(1.0, intensity * 64.0);
            
            vec2 coords = fragTexCoord * renderSize;
            coords = floor(coords / pSize) * pSize;
            coords = coords / renderSize;
            
            finalColor = texture(texture0, coords) * fragColor;
        }";

        // --- NEW: COLOR FILTERS ---
        static FloatTracker colorFilter = new(0f);
        static int activeFilterMode = 0;
        static Shader colorFilterShader;
        static int cfIntensityLoc, cfModeLoc;

        const string ColorFilterShaderCode = @"
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;
        
        uniform float intensity;
        uniform int filterMode;

        void main()
        {
            vec4 texel = texture(texture0, fragTexCoord);
            vec3 color = texel.rgb;
            vec3 outColor = color;
            
            if (filterMode == 0) // Grayscale
            {
                float gray = dot(color, vec3(0.299, 0.587, 0.114));
                outColor = vec3(gray);
            }
            else if (filterMode == 1) // Sepia
            {
                outColor.r = dot(color, vec3(0.393, 0.769, 0.189));
                outColor.g = dot(color, vec3(0.349, 0.686, 0.168));
                outColor.b = dot(color, vec3(0.272, 0.534, 0.131));
            }
            else if (filterMode == 2) // Negative
            {
                outColor = vec3(1.0) - color;
            }
            
            // Mix smoothly between the original color and the filter based on intensity
            finalColor = vec4(mix(color, outColor, intensity), texel.a) * fragColor;
        }";

        // --- NEW: BLOOM ---
        static FloatTracker bloom = new(0f);
        static Shader bloomShader;
        static int bloomRenderSizeLoc, bloomIntensityLoc;

        const string BloomShaderCode = @"
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;

        uniform vec2 renderSize;
        uniform float intensity;

        void main()
        {
            vec4 baseCol = texture(texture0, fragTexCoord);
            float i = clamp(intensity, 0.0, 2.0);
            if (i <= 0.001) { finalColor = baseCol * fragColor; return; }

            vec2 texel = 1.0 / max(renderSize, vec2(1.0));
            vec3 glow = vec3(0.0);
            float totalWeight = 0.0;

            // 9x9 separable-style neighborhood blur weighted toward bright highlights
            for (int y = -2; y <= 2; y++)
            {
                for (int x = -2; x <= 2; x++)
                {
                    float d2 = float(x * x + y * y);
                    float w = exp(-d2 / 3.2);
                    vec2 uv = clamp(fragTexCoord + vec2(float(x), float(y)) * texel * (2.6 + i * 3.8), 0.0, 1.0);
                    vec3 s = texture(texture0, uv).rgb;
                    float luma = dot(s, vec3(0.299, 0.587, 0.114));
                    float knee = smoothstep(0.35, 0.95, luma);
                    glow += s * (0.25 + knee * 1.15) * w;
                    totalWeight += w;
                }
            }

            glow /= max(totalWeight, 0.0001);
            vec3 outRgb = baseCol.rgb + glow * (i * 0.75);
            finalColor = vec4(outRgb, baseCol.a) * fragColor;
        }";

        // --- NEW: RADIAL RIPPLE ---
        static FloatTracker ripple = new(0f);
        static FloatTracker rippleAngle = new(0f);
        static Shader rippleShader;
        static int rippleCenterLoc, rippleIntensityLoc, rippleTimeLoc;

        const string RippleShaderCode = @"
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;

        uniform vec2 center;
        uniform float intensity;
        uniform float time;

        void main()
        {
            float i = clamp(intensity, 0.0, 2.0);
            if (i <= 0.001) { finalColor = texture(texture0, fragTexCoord) * fragColor; return; }

            vec2 toPixel = fragTexCoord - center;
            float dist = length(toPixel);
            vec2 dir = dist > 0.0001 ? toPixel / dist : vec2(0.0);

            // Concentric wave rings expanding outward over time
            float wave = sin(dist * 34.0 - time * 14.0);
            float envelope = exp(-dist * 1.6) * smoothstep(0.0, 0.06, dist);
            float offset = wave * envelope * i * 0.018;

            vec2 uv = clamp(fragTexCoord + dir * offset, 0.0, 1.0);
            vec4 col = texture(texture0, uv);

            // Subtle crest highlight along the wavefront
            float crest = max(0.0, wave) * envelope * i * 0.16;
            finalColor = vec4(col.rgb + vec3(crest), col.a) * fragColor;
        }";

        // --- CHARACTER OUTLINE ---
        static Shader charOutlineShader;
        static int coStepUvLoc, coBoundsLoc, coColorLoc;

        const string CharOutlineShaderCode = @"
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;

        uniform vec2 stepUv;
        uniform vec4 uvBounds;
        uniform vec4 outlineColor;

        float sampleAlpha(vec2 uv)
        {
            if (uv.x < uvBounds.x || uv.x > uvBounds.z || uv.y < uvBounds.y || uv.y > uvBounds.w)
                return 0.0;
            return texture(texture0, uv).a;
        }

        void main()
        {
            bool inside = fragTexCoord.x >= uvBounds.x && fragTexCoord.x <= uvBounds.z &&
                          fragTexCoord.y >= uvBounds.y && fragTexCoord.y <= uvBounds.w;
            vec4 base = inside ? texture(texture0, fragTexCoord) : vec4(0.0);

            // 8-direction ring for a crisp, even thin line
            float a = 0.0;
            a = max(a, sampleAlpha(fragTexCoord + vec2( stepUv.x,  0.0)));
            a = max(a, sampleAlpha(fragTexCoord + vec2(-stepUv.x,  0.0)));
            a = max(a, sampleAlpha(fragTexCoord + vec2( 0.0,  stepUv.y)));
            a = max(a, sampleAlpha(fragTexCoord + vec2( 0.0, -stepUv.y)));
            vec2 diag = stepUv * 0.7071;
            a = max(a, sampleAlpha(fragTexCoord + vec2( diag.x,  diag.y)));
            a = max(a, sampleAlpha(fragTexCoord + vec2(-diag.x,  diag.y)));
            a = max(a, sampleAlpha(fragTexCoord + vec2( diag.x, -diag.y)));
            a = max(a, sampleAlpha(fragTexCoord + vec2(-diag.x, -diag.y)));

            float rim = smoothstep(0.15, 0.65, a) * (1.0 - smoothstep(0.25, 0.75, base.a));
            vec4 spriteCol = base * fragColor;
            vec4 rimCol = vec4(outlineColor.rgb, outlineColor.a * fragColor.a * rim);

            float outA = spriteCol.a + rimCol.a * (1.0 - spriteCol.a);
            vec3 outRgb = outA > 0.001
                ? (spriteCol.rgb * spriteCol.a + rimCol.rgb * rimCol.a * (1.0 - spriteCol.a)) / outA
                : vec3(0.0);
            finalColor = vec4(outRgb, outA);
        }";

        static void DrawOutlinedCharacter(Texture2D tex, Rectangle sourceRec, Rectangle destRec, float scale, Color bodyTint, Color signatureColor)
        {
            if (charOutlineShader.Id == 0)
            {
                Raylib.DrawTexturePro(tex, sourceRec, destRec, Vector2.Zero, 0f, bodyTint);
                return;
            }

            // Slightly stronger on dark backgrounds, subtler on bright ones
            Color bg = bgColor.Current;
            float bgLuma = (0.299f * bg.R + 0.587f * bg.G + 0.114f * bg.B) / 255f;
            float rimAlpha = Lerp(0.82f, 0.42f, Math.Clamp(bgLuma * 1.3f, 0f, 1f));

            float outlinePx = 1.8f + gameBeatPulse * 0.4f;
            float padScreen = MathF.Ceiling(outlinePx) + 1f;
            float padTex = padScreen / Math.Max(0.001f, scale);

            var bounds = new Vector4(
                sourceRec.X / tex.Width,
                sourceRec.Y / tex.Height,
                (sourceRec.X + sourceRec.Width) / tex.Width,
                (sourceRec.Y + sourceRec.Height) / tex.Height
            );
            var stepUv = new Vector2(outlinePx / (tex.Width * scale), outlinePx / (tex.Height * scale));
            var rimVec = new Vector4(signatureColor.R / 255f, signatureColor.G / 255f, signatureColor.B / 255f, rimAlpha);

            var paddedSrc = new Rectangle(sourceRec.X - padTex, sourceRec.Y - padTex, sourceRec.Width + padTex * 2f, sourceRec.Height + padTex * 2f);
            var paddedDest = new Rectangle(destRec.X - padScreen, destRec.Y - padScreen, destRec.Width + padScreen * 2f, destRec.Height + padScreen * 2f);

            Raylib.BeginShaderMode(charOutlineShader);
            Raylib.SetShaderValue(charOutlineShader, coStepUvLoc, stepUv, ShaderUniformDataType.Vec2);
            Raylib.SetShaderValue(charOutlineShader, coBoundsLoc, bounds, ShaderUniformDataType.Vec4);
            Raylib.SetShaderValue(charOutlineShader, coColorLoc, rimVec, ShaderUniformDataType.Vec4);
            Raylib.DrawTexturePro(tex, paddedSrc, paddedDest, Vector2.Zero, 0f, bodyTint);
            Raylib.EndShaderMode();
        }

        static void CheckRenderTargets()
        {
            if (mainTarget.Id == 0 || mainTarget.Texture.Width != screenWidth || mainTarget.Texture.Height != screenHeight)
            {
                if (mainTarget.Id != 0) Raylib.UnloadRenderTexture(mainTarget);
                if (blurTarget.Id != 0) Raylib.UnloadRenderTexture(blurTarget);
                if (fxPing.Id != 0) Raylib.UnloadRenderTexture(fxPing);
                if (fxPong.Id != 0) Raylib.UnloadRenderTexture(fxPong);

                mainTarget = Raylib.LoadRenderTexture(screenWidth, screenHeight);
                blurTarget = Raylib.LoadRenderTexture(screenWidth, screenHeight);
                fxPing = Raylib.LoadRenderTexture(screenWidth, screenHeight);
                fxPong = Raylib.LoadRenderTexture(screenWidth, screenHeight);
            }
        }

        enum ProjectileType { Slash, Orb }
        record CharacterProfile(string Name, float CombatOffset, ProjectileType Projectile, float HitDelay, Color Color);

        static readonly Dictionary<string, CharacterProfile> CharacterRoster = new()
        {
            { "Tehilo", new CharacterProfile("Tehilo", 60f,  ProjectileType.Slash, 0f,   Theme.Accent) }, 
            { "Elyra",  new CharacterProfile("Elyra",  350f, ProjectileType.Orb,   0.3f, new Color(193, 179, 255, 255)) },   
            { "Azaro",  new CharacterProfile("Azaro",  60f,  ProjectileType.Slash, 0f,   new Color(255, 147, 77, 255)) },      
        };

        // These will eventually be set by my Character Select screen
        static string activeTrebleChar = "Tehilo"; 
        static string activeBassChar = "Elyra";

        public static Color Char1Color => CharacterRoster.TryGetValue(activeTrebleChar, out var p) ? p.Color : Theme.Accent;
        public static Color Char2Color => CharacterRoster.TryGetValue(activeBassChar, out var p) ? p.Color : new Color(137, 207, 240, 255);

        public static Color LightBackgroundColor
        {
            get
            {
                Color bg = bgColor.Current;
                // Multiply to keep saturation vibrant, then add a base lift so pure black still pops
                int r = (int)Math.Clamp(bg.R * 1.35f + 40f, 0, 255);
                int g = (int)Math.Clamp(bg.G * 1.35f + 40f, 0, 255);
                int b = (int)Math.Clamp(bg.B * 1.35f + 40f, 0, 255);
                return new Color(r, g, b, (int)bg.A);
            }
        }

        public static bool TryNormalizeDynamicColor(string? raw, out string token)
        {
            string s = (raw ?? "").Trim().ToLowerInvariant();
            if (s is "character 1" or "character1" or "char 1" or "char1") { token = "Character 1"; return true; }
            if (s is "character 2" or "character2" or "char 2" or "char2") { token = "Character 2"; return true; }
            if (s is "light background" or "lightbackground" or "light bg" or "lightbg" or "background" or "bg")
            {
                token = "Light Background";
                return true;
            }
            token = "";
            return false;
        }

        public static bool IsDynamicColor(string? value) => TryNormalizeDynamicColor(value, out _);

        public static Color ResolveColor(string? value, Color fallback)
        {
            if (TryNormalizeDynamicColor(value, out string token))
            {
                return token switch
                {
                    "Character 1"      => Char1Color,
                    "Character 2"      => Char2Color,
                    "Light Background" => LightBackgroundColor,
                    _ => fallback
                };
            }
            return Ui.ParseHex(value, fallback);
        }
        class ActiveProjectile
        {
            public Vector2 StartPos;
            public required Func<Vector2> GetTargetPos; // Added 'required'
            public float TotalTime, Timer;
            public ProjectileType Type;
            public Color Tint;
            public float Size;
            public bool IsBass;
            public required Action OnHit; // Added 'required'
        }

        static readonly List<ActiveProjectile> activeProjectiles = new();

        public static void InitGameplayResources()
        {
            CheckRenderTargets();

            if (motionBlurShader.Id == 0)
            {
                motionBlurShader = Raylib.LoadShaderFromMemory(null, MotionBlurShaderCode);
                mbSpreadLoc = Raylib.GetShaderLocation(motionBlurShader, "spread");
            }
            if (godRaysShader.Id == 0)
            {
                godRaysShader = Raylib.LoadShaderFromMemory(null, GodRayShaderCode);
                lightPosLoc = Raylib.GetShaderLocation(godRaysShader, "lightPos");
                intensityLoc = Raylib.GetShaderLocation(godRaysShader, "intensity");
            }
            if (chromShader.Id == 0)
            {
                chromShader = Raylib.LoadShaderFromMemory(null, ChromaticShaderCode);
                chromIntensityLoc = Raylib.GetShaderLocation(chromShader, "intensity");
            }
            if (pixelShader.Id == 0)
            {
                pixelShader = Raylib.LoadShaderFromMemory(null, PixelShaderCode);
                pixelRenderSizeLoc = Raylib.GetShaderLocation(pixelShader, "renderSize");
                pixelIntensityLoc = Raylib.GetShaderLocation(pixelShader, "intensity");
            }
            if (colorFilterShader.Id == 0)
            {
                colorFilterShader = Raylib.LoadShaderFromMemory(null, ColorFilterShaderCode);
                cfIntensityLoc = Raylib.GetShaderLocation(colorFilterShader, "intensity");
                cfModeLoc = Raylib.GetShaderLocation(colorFilterShader, "filterMode");
            }
            if (bloomShader.Id == 0)
            {
                bloomShader = Raylib.LoadShaderFromMemory(null, BloomShaderCode);
                bloomRenderSizeLoc = Raylib.GetShaderLocation(bloomShader, "renderSize");
                bloomIntensityLoc = Raylib.GetShaderLocation(bloomShader, "intensity");
            }
            if (rippleShader.Id == 0)
            {
                rippleShader = Raylib.LoadShaderFromMemory(null, RippleShaderCode);
                rippleCenterLoc = Raylib.GetShaderLocation(rippleShader, "center");
                rippleIntensityLoc = Raylib.GetShaderLocation(rippleShader, "intensity");
                rippleTimeLoc = Raylib.GetShaderLocation(rippleShader, "time");
            }
            if (charOutlineShader.Id == 0)
            {
                charOutlineShader = Raylib.LoadShaderFromMemory(null, CharOutlineShaderCode);
                coStepUvLoc = Raylib.GetShaderLocation(charOutlineShader, "stepUv");
                coBoundsLoc = Raylib.GetShaderLocation(charOutlineShader, "uvBounds");
                coColorLoc = Raylib.GetShaderLocation(charOutlineShader, "outlineColor");
            }
        }

        /// <summary>
        /// Forces the GL driver to compile every shader program at startup instead of on the first frame that
        /// uses it. macOS defers program compilation to first use, and each compile can cost 100–300 ms behind
        /// the GL-to-Metal translation layer — which showed up as a multi-second freeze on the first gameplay
        /// frame and 100–200 ms hitches the first time each FX fired. One transparent pixel per shader is
        /// enough to make the driver build the program; the draw target and uniforms don't matter here.
        /// Call once after the window and assets are ready, before the main loop starts.
        /// </summary>
        public static void PreWarmShaders()
        {
            CheckRenderTargets();
            EnsureStoryPortraitShader();

            Raylib.BeginDrawing();
            Raylib.ClearBackground(Color.Blank);

            foreach (var rt in new[] { mainTarget, blurTarget, fxPing, fxPong })
            {
                if (rt.Id == 0) continue;
                Raylib.BeginTextureMode(rt);
                Raylib.ClearBackground(Color.Blank);
                Raylib.EndTextureMode();
            }

            var tiny = new Rectangle(0, 0, 1, -1);
            void Warm(Shader s)
            {
                if (s.Id == 0) return;
                Raylib.BeginTextureMode(fxPing);
                Raylib.BeginShaderMode(s);
                Raylib.DrawTextureRec(mainTarget.Texture, tiny, Vector2.Zero, Color.Blank);
                Raylib.EndShaderMode();
                Raylib.EndTextureMode();

                Raylib.BeginShaderMode(s);
                Raylib.DrawTextureRec(mainTarget.Texture, tiny, Vector2.Zero, Color.Blank);
                Raylib.EndShaderMode();
            }

            Warm(motionBlurShader);
            Warm(godRaysShader);
            Warm(chromShader);
            Warm(pixelShader);
            Warm(colorFilterShader);
            Warm(bloomShader);
            Warm(rippleShader);
            Warm(charOutlineShader);
            Warm(storyPortraitShader);

            Raylib.EndDrawing();
        }

        // ---------------- Audio ----------------
        static Music levelMusic;
        static byte[]? levelMusicBytes;
        static GCHandle levelMusicPin;
        static bool hasLevelMusic, musicStarted, musicPaused;
        static string loadedMusicPath = "";
        static float audioSyncOffset;
        static float masterVolume = 1.0f;
        static float baseLevelSyncOffset;
        static float userSyncOffset;
        static bool showControlsHint = true;

        static void ApplySyncOffset() => audioSyncOffset = baseLevelSyncOffset + userSyncOffset;

        /// <summary>
        /// How long after GetMusicTimePlayed() the sound actually reaches your ears, plus the input sampling delay.
        /// raylib's music clock counts audio as "played" when it is handed to the audio device, but the device
        /// buffer (miniaudio: 3 x 10 ms periods) and CoreAudio's output/hardware latency hold it back ~40-45 ms more,
        /// and a key press is only seen at the next frame (about half a frame, ~8 ms, late on average). Without this
        /// every hit was judged ~50 ms late, so Perfect rewarded playing early (and levels needed -0.06 offsets).
        /// The game clock runs on heard time, and timed sounds (metronome) are triggered this far ahead.
        /// </summary>
        public const float AvLatency = 0.05f;

        // ---------------- Input ----------------
        static readonly HashSet<int> heldMidiPitches = new(), heldLaptopPitches = new();
        static readonly HashSet<int> heldPitches = new();
        static readonly HashSet<int> trebleHeldClasses = new(), bassHeldClasses = new();
        static readonly List<int> keysToRemove = new();
        /// <summary>
        /// Which hand each held key belongs to (true = left/bass). A key is given a hand when it's pressed and keeps it
        /// until it's released, the way a real hand would. Re-guessing every frame let one hand "steal" the other's
        /// held notes whenever the next chord came into range.
        /// </summary>
        static readonly Dictionary<int, bool> keyHand = new();
        static readonly Dictionary<int, float> keyPressTime = new();   // level time each held key went down
        static readonly HashSet<int> autoHeld = new();                  // keys autoplay is holding down
        static readonly HashSet<int> autoWantScratch = new();           // scratch for the per-frame autoplay pass
        static readonly List<int> autoReleaseScratch = new();
        static bool twoHandedNow;           // a bass zone and a treble zone are both active

        /// <summary>
        /// Two-tier piano layout:
        ///   Upper manual: Q..P (plus [ for F5) = C4..F5 white keys, 2 3 5 6 7 9 0 = black keys.
        ///   Lower manual: Z..M (plus , . /)    = C3..E4 white keys, S D G H J L ; = black keys.
        /// Hold LeftShift/Down for -1 octave, RightShift/Up for +1 octave.
        /// </summary>
        static readonly (KeyboardKey key, int pitch)[] LaptopKeys =
        {
            // Upper white keys (C4..F5)
            (KeyboardKey.Q, 60), (KeyboardKey.W, 62), (KeyboardKey.E, 64), (KeyboardKey.R, 65),
            (KeyboardKey.T, 67), (KeyboardKey.Y, 69), (KeyboardKey.U, 71), (KeyboardKey.I, 72),
            (KeyboardKey.O, 74), (KeyboardKey.P, 76), (KeyboardKey.LeftBracket, 77),

            // Upper black keys (C#4..D#5, skipping E-F and B-C gaps on 1, 4, 8)
            (KeyboardKey.Two, 61), (KeyboardKey.Three, 63),
            (KeyboardKey.Five, 66), (KeyboardKey.Six, 68), (KeyboardKey.Seven, 70),
            (KeyboardKey.Nine, 73), (KeyboardKey.Zero, 75),

            // Lower white keys (C3..E4)
            (KeyboardKey.Z, 48), (KeyboardKey.X, 50), (KeyboardKey.C, 52), (KeyboardKey.V, 53),
            (KeyboardKey.B, 55), (KeyboardKey.N, 57), (KeyboardKey.M, 59),
            (KeyboardKey.Comma, 60), (KeyboardKey.Period, 62), (KeyboardKey.Slash, 64),

            // Lower black keys (C#3..D#4, skipping E-F and B-C gaps on A, F, K)
            (KeyboardKey.S, 49), (KeyboardKey.D, 51),
            (KeyboardKey.G, 54), (KeyboardKey.H, 56), (KeyboardKey.J, 58),
            (KeyboardKey.L, 61), (KeyboardKey.Semicolon, 63),
        };

        // Stores the octave-shifted MIDI pitch each key was struck at so releasing Shift mid-hold won't change pitch
        static readonly int[] laptopHeldPitch = new int[LaptopKeys.Length];

        static int LaptopOctaveOffset()
        {
            bool down = Raylib.IsKeyDown(KeyboardKey.LeftShift) || Raylib.IsKeyDown(KeyboardKey.Down);
            bool up   = Raylib.IsKeyDown(KeyboardKey.RightShift) || Raylib.IsKeyDown(KeyboardKey.Up);
            return (up ? 12 : 0) - (down ? 12 : 0);
        }

        // ---------------- Feedback ----------------
        static string judgementText = "";
        static Color judgementColor;
        static float judgementTimer;
        const float JudgementDuration = 0.7f;
        static float comboPop, comboBreakTimer, hitZoneFlash, edgeFlash;
        static Color hitZoneFlashColor = Color.White;
        static float attackTimer, hurtTimer, gameBeatPulse;
        static float pinkAttackTimer, pinkHurtTimer;   // the bass-stave character
        static readonly List<(Vector2 a, Vector2 b, float life, Color col)> slashes = new();

        struct EnemyLunge
        {
            public Vector2 StartPos, TargetPos;
            public float Timer, Duration;
            public float Scale, Phase;
            public EnemyFamily Family;
            public int Acc;
            public Color Tint;
        }
        static readonly List<EnemyLunge> enemyLunges = new();

        static float VisibleEnemyX(float rawX, bool isBass) =>
            Math.Max(rawX, (isBass ? PinkX : hitZoneX) + 46f);

        static void SpawnEnemyLunge(float startX, float y, float scale, Color tint, EnemyFamily family, int acc, float phase, bool isBass)
        {
            float targetX = (isBass ? PinkX : hitZoneX) - 6f;
            float clampedStartX = Math.Clamp(startX, targetX + 42f, targetX + 130f);
            enemyLunges.Add(new EnemyLunge
            {
                StartPos = new Vector2(clampedStartX, y),
                TargetPos = new Vector2(targetX, y),
                Timer = 0.24f,
                Duration = 0.24f,
                Scale = scale,
                Phase = phase,
                Family = family,
                Acc = acc,
                Tint = tint
            });
        }

        // ---------------- Editor access ----------------
        public static float SongTime => levelTimer;
        public static Chart CurrentChart => chart;
        public static LevelData CurrentLevel => level;
        public static int HitZoneX => hitZoneX;
        public static float StaffAnchorY(bool followStave) => followStave ? trebleY : centerStaffY;
        public static float Scroll => PixelsPerBeat / Math.Max(0.01f, chart.SecondsPerBeat(levelTimer));
        public static float TimeToX(float t) => hitZoneX + (float)(chart.BeatPosition(t) - chart.BeatPosition(levelTimer)) * PixelsPerBeat;
        public static float XToTime(float x) => levelTimer + ((x - hitZoneX) / PixelsPerBeat) * chart.SecondsPerBeat(levelTimer);
        public static MusicSymbol? FindNearestSymbol(Vector2 mouse, float maxDist = 42f)
        {
            MusicSymbol? best = null;
            float bestDist = maxDist;
            foreach (var s in chart.Symbols)
            {
                if (s.IsRest || s.IsTiedTail) continue;
                float x = SymbolX(s);
                if (x < -40 || x > screenWidth + 40) continue;
                float d = Vector2.Distance(mouse, new Vector2(x, NoteY(s)));
                if (d < bestDist) { bestDist = d; best = s; }
            }
            return best;
        }
        public static Vector2 SymbolScreenPos(MusicSymbol s) => new(SymbolX(s), NoteY(s));
        public static float LevelEndTime => levelEndTime;
        public static float LeadInTime => chart.LeadIn;
        public static string CurrentJsonPath => currentJsonPath;

        static readonly List<(int pitch, float time)> recentFreestyleNotes = new();
        static string freestyleBannerText = "";
        static float freestyleBannerTimer;

        static FreestyleSection? ActiveFreestyleAt(float t)
        {
            foreach (var f in chart.Freestyles)
                if (t >= f.StartTime && t <= f.EndTime) return f;
            return null;
        }

        // Reused buffers: these run on every freestyle keypress, allocating here causes GC stutter mid-run.
        static readonly HashSet<int> pocketScratch = new();
        static readonly List<int> expiredCooldownsScratch = new();
        static readonly int[] PentaMajor = { 0, 2, 4, 7, 9 };
        static readonly int[] PentaMinor = { 0, 3, 5, 7, 10 };

        static HashSet<int> GetPocketPitchClasses(float t, string style)
        {
            var pocket = pocketScratch;
            pocket.Clear();

            // Include pitch classes from any active or nearby chord zone
            foreach (var z in chart.Zones)
                if (t >= z.StartTime - 0.25f && t <= z.EndTime + 0.25f)
                    foreach (int pc in z.PitchClasses) pocket.Add(pc);

            // Fallback / supplement: major or minor pentatonic around C (or first active zone root)
            int rootPc = pocket.Count > 0 ? pocket.First() : 0;
            bool minor = style.Equals("Minor", StringComparison.OrdinalIgnoreCase);
            int[] pentaOffsets = minor ? PentaMinor : PentaMajor;
            foreach (int off in pentaOffsets) pocket.Add((rootPc + off) % 12);

            return pocket;
        }

        static bool HasDirectionalRun(List<(int pitch, float time)> history, float now)
        {
            // Look at the last 3+ notes within 1.1 seconds (no LINQ: runs on every keypress)
            (int pitch, float time) newest = default, mid = default, oldest = default;
            int found = 0;
            for (int i = history.Count - 1; i >= 0 && found < 3; i--)
            {
                if (now - history[i].time > 1.1f) break;
                if (found == 0) newest = history[i];
                else if (found == 1) mid = history[i];
                else oldest = history[i];
                found++;
            }
            if (found < 3) return false;

            // oldest -> mid -> newest, exactly the tail the LINQ version looked at
            int d1 = mid.pitch - oldest.pitch;
            int d2 = newest.pitch - mid.pitch;

            bool ascending = d1 > 0 && d2 > 0 && Math.Abs(d1) <= 7 && Math.Abs(d2) <= 7;
            bool descending = d1 < 0 && d2 < 0 && Math.Abs(d1) <= 7 && Math.Abs(d2) <= 7;
            return ascending || descending;
        }

        static void TryScoreFreestyleNote(int pitch)
        {
            var fs = ActiveFreestyleAt(levelTimer);
            if (fs == null) return;

            // Prune stale per-pitch cooldowns
            if (fs.PitchCooldowns.Count > 0)
            {
                expiredCooldownsScratch.Clear();
                foreach (var kv in fs.PitchCooldowns)
                    if (levelTimer - kv.Value >= 0.12f) expiredCooldownsScratch.Add(kv.Key);
                foreach (int k in expiredCooldownsScratch) fs.PitchCooldowns.Remove(k);
            }

            if (fs.PitchCooldowns.ContainsKey(pitch)) return; // 0.12s per-pitch anti-spam cooldown

            var pocket = GetPocketPitchClasses(levelTimer, fs.Style);
            int pc = ((pitch % 12) + 12) % 12;
            if (!pocket.Contains(pc)) return; // Neutral / non-pocket notes: 0 pts, no penalty

            fs.PitchCooldowns[pitch] = levelTimer;
            recentFreestyleNotes.Add((pitch, levelTimer));
            if (recentFreestyleNotes.Count > 12) recentFreestyleNotes.RemoveAt(0);

            int gained = 30;
            string label = "FREESTYLE +30";

            if (fs.RunCooldownTimer <= 0f && HasDirectionalRun(recentFreestyleNotes, levelTimer))
            {
                gained += 180;
                fs.RunCooldownTimer = 1.2f; // 1.2s run cooldown
                recentFreestyleNotes.Clear();
                label = "RUN! +210";
                freestyleBannerText = "RUN! +180";
                freestyleBannerTimer = 0.85f;
            }

            score += gained;
            fs.EarnedPoints += gained;
            combo++;
            maxCombo = Math.Max(maxCombo, combo);
            comboPop = 1f;
            health = Math.Min(MaxHealth, health + 1.5f);

            if (fs.EarnedPoints >= fs.TargetPoints && !fs.Completed)
            {
                fs.Completed = true;
                freestyleBannerText = "FREESTYLE COMPLETE!";
                freestyleBannerTimer = 1.1f;
                Fx.Ring(new Vector2(hitZoneX, floorY - 50), Theme.Gold, 25, 160, 0.5f, 10);
            }

            // Active fighter attacks enemy directly during freestyle
            bool useBass = BassHand(pitch < 60);
            var target = chart.Symbols.FirstOrDefault(s => s.IsPlayable && !s.EnemyResolved && s.TimeSeconds >= levelTimer - 0.15f);
            if (target != null)
            {
                KillEnemy(
                    () => new Vector2(EnemyX(target.TimeSeconds, target.OnBassStaff), EnemyY(target) - 24),
                    Theme.Perfect,
                    0.85f,
                    useBass,
                    () => target.EnemyResolved = true
                );
            }
            else
            {
                KillEnemy(
                    () => new Vector2(hitZoneX + 260f, floorY - 40f),
                    Theme.Perfect,
                    0.75f,
                    useBass,
                    () => { }
                );
            }

            ShowJudgement(label, Theme.Perfect);
        }

        // =====================================================================
        //  Loading
        // =====================================================================
        static void StartLevel(string midiPath, string? previewJson = null, float? startAt = null)
        {
            isPracticeRun = false;
            lastMetronomeBeat = int.MinValue;
            ResetStoryStruggleTracking();
            beatPulseEnabled = BeatPulseOnAt(startAt ?? -chart.LeadIn);
            Array.Clear(laptopHeldPitch);
            
            string jsonPath = Path.ChangeExtension(midiPath, ".json");
            if (!File.Exists(jsonPath))
                jsonPath = Path.ChangeExtension(GetBaseLevelPath(midiPath), ".json");

            // Restarting while the editor has unsaved edits keeps those edits instead of reloading the file.
            if (previewJson == null && editor.HasLevel && editor.Dirty && PathsEqual(editor.JsonPath, jsonPath))
                previewJson = editor.GetPreviewJson();

            var warnings = new List<string>();
            string? json = previewJson ?? (File.Exists(jsonPath) ? File.ReadAllText(jsonPath) : null);
            bool triplets = LevelLoader.TripletsEnabled(json);
            // The chart (notes from the MIDI) is only rebuilt when it has to be: a new file, a fresh start, or the
            // level's "Triplets" setting changed in the editor.
            if (previewJson == null || midiPath != loadedChartPath || chart.DetectTriplets != triplets)
            {
                chart = LevelLoader.LoadChart(midiPath, warnings, triplets);
                loadedChartPath = midiPath;
            }
            else chart.ResetRuntimeState();

            currentMidiPath = midiPath;
            currentJsonPath = jsonPath;
            if (previewJson == null) editor.OpenLevel(jsonPath);

            level = LevelLoader.LoadLevel(json, chart, n => GetTexture(n));
            level.Warnings.InsertRange(0, warnings);
            LevelLoader.ApplyNotationOverrides(chart, level, EventAppliesToCurrentDifficulty);
            // Stem directions depend on when the bass clef is showing, which comes from the level's JSON events.
            LevelLoader.LayoutStems(chart, BassClefOnAt);
            RebuildLowNoteSpans();  
            foreach (var w in level.Warnings) Console.WriteLine("[Level] " + w);

            // Reset run state
            score = combo = maxCombo = 0;
            Array.Clear(judgeCounts);
            accuracySum = accuracyCount = 0;
            displayScore = 0;
            health = displayHealth = MaxHealth;
            isGameOver = isPaused = false;
            overlayAlpha = 0f;
            judgementTimer = comboPop = comboBreakTimer = hitZoneFlash = edgeFlash = attackTimer = hurtTimer = 0f;
            pinkAttackTimer = pinkHurtTimer = 0f;
            slashes.Clear();
            enemyLunges.Clear();
            activeProjectiles.Clear();
            heldMidiPitches.Clear();
            keyHand.Clear(); keyPressTime.Clear(); autoHeld.Clear();
            while (MidiInput.Queue.TryDequeue(out _)) { }
            Fx.Clear();
            bassClefTarget = level.Config.InitialBassClef;
            bassClefTransition = bassClefTarget ? 1f : 0f;
            lowNoteGuideTarget = level.Config.InitialLowNoteGuide;
            lowNoteGuideTransition = lowNoteGuideTarget ? 1f : 0f;
            highNoteGuideTarget = level.Config.InitialHighNoteGuide;
            highNoteGuideTransition = highNoteGuideTarget ? 1f : 0f;
            keyHintsTarget = level.Config.InitialKeyHints;
            keyHintsTransition = keyHintsTarget ? 1f : 0f;
            staveBackdropTarget = false; 
            staveBackdropTransition = 0f; 
            motionBlur = new FloatTracker(0f);
            
            godRays = new FloatTracker(0f);
            godRayAngle = new FloatTracker(0f);

            if (godRaysShader.Id == 0)
            {
                godRaysShader = Raylib.LoadShaderFromMemory(null, GodRayShaderCode);
                lightPosLoc = Raylib.GetShaderLocation(godRaysShader, "lightPos");
                intensityLoc = Raylib.GetShaderLocation(godRaysShader, "intensity");
            }

            chromatic = new FloatTracker(0f);

            if (chromShader.Id == 0)
            {
                chromShader = Raylib.LoadShaderFromMemory(null, ChromaticShaderCode);
                chromIntensityLoc = Raylib.GetShaderLocation(chromShader, "intensity");
            }

            pixelation = new FloatTracker(0f);

            if (pixelShader.Id == 0)
            {
                pixelShader = Raylib.LoadShaderFromMemory(null, PixelShaderCode);
                pixelRenderSizeLoc = Raylib.GetShaderLocation(pixelShader, "renderSize");
                pixelIntensityLoc = Raylib.GetShaderLocation(pixelShader, "intensity");
            }

            colorFilter = new FloatTracker(0f);
            activeFilterMode = 0;

            if (colorFilterShader.Id == 0)
            {
                colorFilterShader = Raylib.LoadShaderFromMemory(null, ColorFilterShaderCode);
                cfIntensityLoc = Raylib.GetShaderLocation(colorFilterShader, "intensity");
                cfModeLoc = Raylib.GetShaderLocation(colorFilterShader, "filterMode");
            }

            var cfg = level.Config;
            static string? DynToken(string? hex) => IsDynamicColor(hex) ? hex : null;

            bgColor = new ColorTracker(ResolveColor(cfg.InitialBackgroundColorHex, Color.DarkGray));
            staveColor = new ColorTracker(ResolveColor(cfg.InitialStaveColorHex, Color.White), DynToken(cfg.InitialStaveColorHex));
            noteColor = new ColorTracker(ResolveColor(cfg.InitialNoteColorHex, Color.White), DynToken(cfg.InitialNoteColorHex));
            floorColor = new ColorTracker(ResolveColor(cfg.InitialFloorColorHex, Color.White), DynToken(cfg.InitialFloorColorHex));
            currentBackground = GetTexture(cfg.InitialBackground ?? "bg_default", false);
            currentFloor = GetTexture(cfg.InitialFloor ?? "floor_default", false);
            baseLevelSyncOffset = cfg.AudioSyncOffset ?? 0f;
            ApplySyncOffset();
            recentFreestyleNotes.Clear();
            freestyleBannerText = "";
            freestyleBannerTimer = 0f;
            ApplySyncOffset();

            // Make room for the key signature so it never sits under the hit zone.
            int keyCount = chart.MaxKeySigCount;
            hitZoneX = BaseHitZoneX + (keyCount > 0 ? keyCount * 16 + 10 : 0);

            float lastZone = chart.Zones.Count > 0 ? chart.Zones.Max(z => z.EndTime) : 0f;
            levelEndTime = Math.Max(Math.Max(chart.LastMusicTime, lastZone), level.LastEventTime) + 2f;

            if (previewJson == null || midiPath != loadedMusicPath) LoadLevelMusic(midiPath);
            StopLevelMusic();

            levelTimer = startAt ?? -chart.LeadIn;
            if (startAt.HasValue) FastForwardTo(startAt.Value);

            // Loading a chart (MIDI parsing, symbol building, JSON) leaves a lot of short-lived garbage. Collect it
            // now, during the transition, instead of letting a full collection land in the middle of the song.
            // (Skipped for editor previews, which restart the level often.)
            if (previewJson == null)
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        }

        static void StartPracticeLevel(Chart practiceChart, LevelData practiceLevel, string? backingWavPath = null)
        {
            isPracticeRun = true;
            lastMetronomeBeat = int.MinValue;
            chart = practiceChart;
            level = practiceLevel;
            currentMidiPath = "";
            currentJsonPath = "";
            loadedChartPath = "";
            editor.IsOpen = false;
            Array.Clear(laptopHeldPitch);

            LevelLoader.LayoutStems(chart, _ => level.Config.InitialBassClef);
            RebuildLowNoteSpans();

            score = combo = maxCombo = 0;
            Array.Clear(judgeCounts);
            accuracySum = accuracyCount = 0;
            displayScore = 0;
            health = displayHealth = MaxHealth;
            isGameOver = isPaused = false;
            overlayAlpha = 0f;
            judgementTimer = comboPop = comboBreakTimer = hitZoneFlash = edgeFlash = attackTimer = hurtTimer = 0f;
            pinkAttackTimer = pinkHurtTimer = 0f;
            slashes.Clear();
            enemyLunges.Clear();
            activeProjectiles.Clear();
            heldMidiPitches.Clear();
            keyHand.Clear(); keyPressTime.Clear(); autoHeld.Clear();
            while (MidiInput.Queue.TryDequeue(out _)) { }
            Fx.Clear();

            bassClefTarget = level.Config.InitialBassClef;
            bassClefTransition = bassClefTarget ? 1f : 0f;
            lowNoteGuideTarget = level.Config.InitialLowNoteGuide;
            lowNoteGuideTransition = lowNoteGuideTarget ? 1f : 0f;
            highNoteGuideTarget = level.Config.InitialHighNoteGuide;
            highNoteGuideTransition = highNoteGuideTarget ? 1f : 0f;
            keyHintsTarget = level.Config.InitialKeyHints;
            keyHintsTransition = keyHintsTarget ? 1f : 0f;
            staveBackdropTarget = false;
            staveBackdropTransition = 0f;
            beatPulseEnabled = true;

            motionBlur = new FloatTracker(0f);
            godRays = new FloatTracker(0f);
            godRayAngle = new FloatTracker(0f);
            chromatic = new FloatTracker(0f);
            pixelation = new FloatTracker(0f);
            colorFilter = new FloatTracker(0f);
            bloom = new FloatTracker(0f);
            ripple = new FloatTracker(0f);
            rippleAngle = new FloatTracker(0f);

            var cfg = level.Config;
            bgColor = new ColorTracker(ResolveColor(cfg.InitialBackgroundColorHex, Color.DarkGray));
            staveColor = new ColorTracker(ResolveColor(cfg.InitialStaveColorHex, Color.White));
            noteColor = new ColorTracker(ResolveColor(cfg.InitialNoteColorHex, Color.White));
            floorColor = new ColorTracker(ResolveColor(cfg.InitialFloorColorHex, Color.White));
            currentBackground = GetTexture(cfg.InitialBackground ?? "bg_default", false);
            currentFloor = GetTexture(cfg.InitialFloor ?? "floor_default", false);
            recentFreestyleNotes.Clear();
            freestyleBannerText = "";
            freestyleBannerTimer = 0f;

            int keyCount = chart.MaxKeySigCount;
            hitZoneX = BaseHitZoneX + (keyCount > 0 ? keyCount * 16 + 10 : 0);

            float lastZone = chart.Zones.Count > 0 ? chart.Zones.Max(z => z.EndTime) : 0f;
            levelEndTime = Math.Max(chart.LastMusicTime, lastZone) + 1.5f;

            StopLevelMusic();
            levelTimer = -chart.LeadIn;
            UnloadLevelMusic();
            if (!string.IsNullOrEmpty(backingWavPath) && File.Exists(backingWavPath))
            {
                levelMusic = Raylib.LoadMusicStream(backingWavPath);
                levelMusic.Looping = false;
                hasLevelMusic = levelMusic.FrameCount > 0;
                loadedMusicPath = backingWavPath;
                // Backing WAV starts at levelTimer = -chart.LeadIn (count-in is baked into bar 2 of lead-in)
                baseLevelSyncOffset = -chart.LeadIn;
                ApplySyncOffset();   // drills honour the pause-menu audio sync too
            }
            else
            {
                baseLevelSyncOffset = 0f;
                ApplySyncOffset();
            }

            levelTimer = -chart.LeadIn;
        }

        static bool EventAppliesToCurrentDifficulty(LevelEvent e) =>
            e.Diffs is not { Count: > 0 } || e.Diffs.Contains(GetDifficultyIndex(currentMidiPath));

        /// <summary>Whether the bass clef (second stave) is on at time t, according to the level's ToggleBassClef events.</summary>
        static bool BassClefOnAt(float t)
        {
            bool on = level.Config.InitialBassClef;
            foreach (var e in level.Events)   // sorted by time
            {
                if (e.Data.TimeSeconds > t + 0.01f) break;
                if (!EventAppliesToCurrentDifficulty(e.Data)) continue;
                if (e.Data.EventType == "ToggleBassClef") on = e.Data.ToggleState ?? false;
            }
            return on;
        }

        static bool PathsEqual(string a, string b) =>
            string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        /// <summary>Puts the level into the exact state it would be in at time t (used by the editor to preview from anywhere).</summary>
        static void FastForwardTo(float t)
        {
            foreach (var s in chart.Symbols)
                if (s.IsPlayable && s.TimeSeconds < t - 0.01f) { s.Skipped = true; s.EnemyResolved = true; }
            foreach (var z in chart.Zones)
                if (z.StartTime < t) { z.IsScored = z.HasStruck = z.EnemyResolved = true; }
            replayingEvents = true;   // state only: no shakes or bursts from events the playhead has already passed
            try
            {
                foreach (var e in level.Events)
                    if (e.Data.TimeSeconds <= t) { e.HasTriggered = true; TriggerEvent(e.Data); }
            }
            finally { replayingEvents = false; }

            gameBeatPulse = ComputeGameBeatPulse(t);

            bassClefTransition = bassClefTarget ? 1f : 0f;
            staveBackdropTransition = staveBackdropTarget ? 1f : 0f;
            lowNoteGuideTransition = lowNoteGuideTarget ? 1f : 0f;
            highNoteGuideTransition = highNoteGuideTarget ? 1f : 0f;
            keyHintsTransition = keyHintsTarget ? 1f : 0f;
            motionBlur.Update(t);
            godRays.Update(t);
            godRayAngle.Update(t);
            chromatic.Update(t);
            pixelation.Update(t);
            colorFilter.Update(t);
            bloom.Update(t);
            ripple.Update(t);
            rippleAngle.Update(t);
            bgColor.Update(t); staveColor.Update(t); noteColor.Update(t); floorColor.Update(t);
            beatPulseEnabled = BeatPulseOnAt(t);
        }

        static void LoadLevelMusic(string midiPath)
        {
            UnloadLevelMusic();
            string? audio = FindLevelAudio(midiPath);
            if (audio != null)
            {
                string ext = Path.GetExtension(audio).ToLowerInvariant();
                levelMusicBytes = File.ReadAllBytes(audio);
                levelMusicPin = GCHandle.Alloc(levelMusicBytes, GCHandleType.Pinned);
                levelMusic = Raylib.LoadMusicStreamFromMemory(ext, levelMusicBytes);
                levelMusic.Looping = false;
                hasLevelMusic = levelMusic.FrameCount > 0;
                loadedMusicPath = midiPath;
            }
        }

        /// <summary>The song for a level: level1.mid -> level1.mp3 (or .ogg / .wav).</summary>
        static string? FindLevelAudio(string midiPath)
        {
            string basePath = GetBaseLevelPath(midiPath);
            foreach (var ext in new[] { ".wav", ".ogg", ".mp3" })
            {
                string path = Path.ChangeExtension(midiPath, ext);
                if (FileExistsCached(path)) return path;

                string sharedPath = Path.ChangeExtension(basePath, ext);
                if (FileExistsCached(sharedPath)) return sharedPath;
            }
            return null;
        }

        static void UnloadLevelMusic()
        {
            if (hasLevelMusic) Raylib.UnloadMusicStream(levelMusic);
            if (levelMusicPin.IsAllocated) levelMusicPin.Free();
            levelMusicBytes = null;
            hasLevelMusic = musicStarted = musicPaused = false;
            loadedMusicPath = "";
        }

        static void StopLevelMusic()
        {
            if (hasLevelMusic) Raylib.StopMusicStream(levelMusic);
            musicStarted = musicPaused = false;
        }

        // =====================================================================
        //  Frame
        // =====================================================================
        // Scratch buffers reused by the per-frame draw pass so it never allocates (GC = stutter).
        static readonly HashSet<uint> activeAnimsScratch = new();
        static readonly List<MusicSymbol> tupletNotesScratch = new();
        // Post-process pass ids, in application order. Index into DrawFxPass.
        const int PassChromatic = 0, PassGodRays = 1, PassPixelation = 2, PassColorFilter = 3, PassBloom = 4, PassRipple = 5;
        static readonly int[] passesScratch = new int[6];

        static void DrawFxPass(int pass, Texture2D inputTex, Rectangle srcRect)
        {
            switch (pass)
            {
                case PassChromatic:
                    Raylib.BeginShaderMode(chromShader);
                    Raylib.SetShaderValue(chromShader, chromIntensityLoc, chromatic.Current, ShaderUniformDataType.Float);
                    Raylib.DrawTextureRec(inputTex, srcRect, Vector2.Zero, Color.White);
                    Raylib.EndShaderMode();
                    break;
                case PassGodRays:
                {
                    float rad = godRayAngle.Current * (MathF.PI / 180f);
                    Vector2 lightPos = new Vector2(0.5f - MathF.Cos(rad) * 0.8f, 0.5f - MathF.Sin(rad) * 0.8f);
                    Raylib.BeginShaderMode(godRaysShader);
                    Raylib.SetShaderValue(godRaysShader, lightPosLoc, lightPos, ShaderUniformDataType.Vec2);
                    Raylib.SetShaderValue(godRaysShader, intensityLoc, godRays.Current, ShaderUniformDataType.Float);
                    Raylib.DrawTextureRec(inputTex, srcRect, Vector2.Zero, Color.White);
                    Raylib.EndShaderMode();
                    break;
                }
                case PassPixelation:
                    Raylib.BeginShaderMode(pixelShader);
                    Raylib.SetShaderValue(pixelShader, pixelRenderSizeLoc, new Vector2(screenWidth, screenHeight), ShaderUniformDataType.Vec2);
                    Raylib.SetShaderValue(pixelShader, pixelIntensityLoc, pixelation.Current, ShaderUniformDataType.Float);
                    Raylib.DrawTextureRec(inputTex, srcRect, Vector2.Zero, Color.White);
                    Raylib.EndShaderMode();
                    break;
                case PassColorFilter:
                    Raylib.BeginShaderMode(colorFilterShader);
                    Raylib.SetShaderValue(colorFilterShader, cfIntensityLoc, colorFilter.Current, ShaderUniformDataType.Float);
                    Raylib.SetShaderValue(colorFilterShader, cfModeLoc, activeFilterMode, ShaderUniformDataType.Int);
                    Raylib.DrawTextureRec(inputTex, srcRect, Vector2.Zero, Color.White);
                    Raylib.EndShaderMode();
                    break;
                case PassBloom:
                    Raylib.BeginShaderMode(bloomShader);
                    Raylib.SetShaderValue(bloomShader, bloomRenderSizeLoc, new Vector2(screenWidth, screenHeight), ShaderUniformDataType.Vec2);
                    Raylib.SetShaderValue(bloomShader, bloomIntensityLoc, bloom.Current, ShaderUniformDataType.Float);
                    Raylib.DrawTextureRec(inputTex, srcRect, Vector2.Zero, Color.White);
                    Raylib.EndShaderMode();
                    break;
                case PassRipple:
                {
                    float rad = rippleAngle.Current * (MathF.PI / 180f);
                    Vector2 center = new(
                        Math.Clamp((hitZoneX + MathF.Cos(rad) * 180f) / Math.Max(1f, screenWidth), 0.05f, 0.95f),
                        Math.Clamp((centerStaffY + MathF.Sin(rad) * 140f) / Math.Max(1f, screenHeight), 0.05f, 0.95f)
                    );
                    Raylib.BeginShaderMode(rippleShader);
                    Raylib.SetShaderValue(rippleShader, rippleCenterLoc, center, ShaderUniformDataType.Vec2);
                    Raylib.SetShaderValue(rippleShader, rippleIntensityLoc, ripple.Current, ShaderUniformDataType.Float);
                    Raylib.SetShaderValue(rippleShader, rippleTimeLoc, levelTimer, ShaderUniformDataType.Float);
                    Raylib.DrawTextureRec(inputTex, srcRect, Vector2.Zero, Color.White);
                    Raylib.EndShaderMode();
                    break;
                }
            }
        }

        static void UpdateAndDrawGameplay(float frameDt)        {
            // Pause menu
            if (!isGameOver && !isTransitioning && !editor.WantsKeyboard && Raylib.IsKeyPressed(KeyboardKey.Escape))
                isPaused = !isPaused;

            beatPulseEnabled = BeatPulseOnAt(levelTimer);
            float rawBeatPulse = BeatPulseAt(levelTimer);
            gameBeatPulse = beatPulseEnabled ? rawBeatPulse : 0f;

            bool editorFrozen = editor.IsOpen && editor.Paused;
            bool running = !isPaused && !isGameOver && !editorFrozen && !isTransitioning;
            float dt = running ? frameDt : 0f;

            levelTimer += dt;
            // The song keeps going through the wipe at the end of the level (it carries on over the results screen)
            bool endingWipe = isTransitioning && !isGameOver && !isPaused && levelTimer > levelEndTime;
            UpdateLevelMusic(running || endingWipe, dt);
            if (running && isPracticeRun) UpdatePracticeMetronome();

            screenLayout();
            gameBeatPulse = ComputeGameBeatPulse(levelTimer);

            // --- RUBATO / ACCELERANDO FORGIVENESS ---
            // Compare the tempo right now to the tempo 1.5 seconds ago
            float currentSPB = chart.SecondsPerBeat(levelTimer);
            float pastSPB = chart.SecondsPerBeat(Math.Max(0f, levelTimer - 1.5f));
            float ratio = (currentSPB > 0 && pastSPB > 0) ? pastSPB / currentSPB : 1f;
            
            // If slowing down, flip the ratio so the window still widens
            if (ratio < 1f && ratio > 0f) ratio = 1f / ratio;
            
            // Cap the forgiveness at a 40% increase so instant tempo jumps don't break the game
            windowMultiplier = Math.Clamp(ratio, 1f, 1.4f);

            if (running) HandleInput();
            else DrainInput();

            TriggerDueEvents();
            UpdateNotesAndZones(dt);

            bgColor.Update(levelTimer); staveColor.Update(levelTimer); noteColor.Update(levelTimer); floorColor.Update(levelTimer);
            bassClefTransition = Ease.Damp(bassClefTransition, bassClefTarget ? 1f : 0f, 4f, dt);
            staveBackdropTransition = Ease.Damp(staveBackdropTransition, staveBackdropTarget ? 1f : 0f, 4f, dt);
            lowNoteGuideTransition = Ease.Damp(lowNoteGuideTransition, lowNoteGuideTarget ? 1f : 0f, 4f, dt);
            highNoteGuideTransition = Ease.Damp(highNoteGuideTransition, highNoteGuideTarget ? 1f : 0f, 4f, dt);
            keyHintsTransition = Ease.Damp(keyHintsTransition, keyHintsTarget ? 1f : 0f, 4f, dt);
            motionBlur.Update(levelTimer);
            godRays.Update(levelTimer);
            godRayAngle.Update(levelTimer);
            chromatic.Update(levelTimer);
            pixelation.Update(levelTimer);
            colorFilter.Update(levelTimer);
            bloom.Update(levelTimer);
            ripple.Update(levelTimer);
            rippleAngle.Update(levelTimer);

            displayScore = Ease.Damp(displayScore, score, 12f, frameDt);
            displayHealth = Ease.Damp(displayHealth, health, 10f, frameDt);
            if (running) TickFeedback(dt);
            Fx.Update(dt);
            if (!running) Fx.SettleShake(frameDt);   // particles freeze on pause, but a shake must never get stuck on

            // ---------- Draw ----------
            CheckRenderTargets();

            // Refresh flattened animated sprite textures before drawing the frame
            float animTime = (editor.IsOpen && editor.Paused) ? (float)Raylib.GetTime() : levelTimer;
            float animPulse = (editor.IsOpen && editor.Paused)
                ? MathF.Pow(1f - (animTime * 2f % 1f), 3f)
                : gameBeatPulse;

            // Reused between frames so the draw pass doesn't allocate (GC = stutter).
            activeAnimsScratch.Clear();
            foreach (var d in level.Decorations)
            {
                if (!ProceduralDecorations.IsAnimated(d.Texture.Id)) continue;
                if (d.DespawnTime > 0 && levelTimer > d.DespawnTime) continue;
                if (d.IsStatic)
                {
                    if (levelTimer < d.SpawnTime) continue;
                }
                else
                {
                    float dx = NoteX(d.SpawnTime) + d.XOffset;
                    if (dx < -300 || dx > screenWidth + 300) continue;
                }
                activeAnimsScratch.Add(d.Texture.Id);
            }
            ProceduralDecorations.UpdateAnimatedTextures(animTime, animPulse, activeAnimsScratch);

            // Determine whether any post-process pass or motion blur needs the off-screen FBO this frame
            int passCount = 0;
            if (chromatic.Current > 0.01f) passesScratch[passCount++] = PassChromatic;
            if (godRays.Current > 0.001f) passesScratch[passCount++] = PassGodRays;
            if (pixelation.Current > 0.01f) passesScratch[passCount++] = PassPixelation;
            if (colorFilter.Current > 0.01f) passesScratch[passCount++] = PassColorFilter;
            if (bloom.Current > 0.001f) passesScratch[passCount++] = PassBloom;
            if (ripple.Current > 0.001f) passesScratch[passCount++] = PassRipple;
            if (passCount > 3) passCount = 3;

            bool useOffscreen = motionBlur.Current > 0.01f || passCount > 0;
            if (useOffscreen) CheckRenderTargets();

            // 1. Draw gameplay directly to screen when no FX are active, or into mainTarget when FX need it
            if (useOffscreen) Raylib.BeginTextureMode(mainTarget);
            DrawBackground();

            if (motionBlur.Current > 0.01f)
            {
                float trailAlpha = Math.Clamp(motionBlur.Current, 0f, 0.95f);
                var trailRect = new Rectangle(0, 0, blurTarget.Texture.Width, -blurTarget.Texture.Height);
                float stepUvX = (Scroll * dt) / Math.Max(1f, screenWidth);
                Vector2 spread = new Vector2(stepUvX, 0f);

                Raylib.BeginShaderMode(motionBlurShader);
                Raylib.SetShaderValue(motionBlurShader, mbSpreadLoc, spread, ShaderUniformDataType.Vec2);
                Raylib.DrawTextureRec(blurTarget.Texture, trailRect, Vector2.Zero, new Color(255, 255, 255, (int)(trailAlpha * 255)));
                Raylib.EndShaderMode();
            }

            var cam = new Camera2D { Zoom = 1f, Offset = Fx.ShakeOffset };
            Raylib.BeginMode2D(cam);

            DrawGradients("Behind Stave");
            
            if (staveBackdropTransition > 0.01f)
            {
                float top = trebleY - 100;
                float bottom = bassY + 8 * StepSpacing + 100;
                Color edgeCol = Faded(LightBackgroundColor, staveBackdropTransition * 0.55f);

                Raylib.DrawRectangle(0, (int)top, screenWidth, (int)(bottom - top), new Color(0, 0, 0, (int)(160 * staveBackdropTransition)));
                Raylib.DrawLineEx(new Vector2(0, top), new Vector2(screenWidth, top), 2, edgeCol);
                Raylib.DrawLineEx(new Vector2(0, bottom), new Vector2(screenWidth, bottom), 2, edgeCol);
            }

            DrawZones(dt);
            DrawStaff();
            DrawZoneTails();
            DrawDecorations();
            DrawLevelParticles();
            DrawBeams();
            DrawTuplets();

            DrawGradients("Above Stave");  // Above stave/decorations, behind floor & notes

            DrawCombatLane();
            DrawLowNoteBrackets();
            DrawSymbols();
            DrawNoteTags();
            DrawHeldKeys();
            DrawZonePills();
            DrawIntroGuides();
            DrawSlashes();
            Fx.Draw();

            DrawGradients("Foreground");
            Raylib.EndMode2D();

            // 3. Collect up to 3 active post-process passes and ping-pong between fxPing and fxPong
            // (int ids into DrawFxPass instead of allocating delegate closures every frame)

            if (useOffscreen)
            {
                Raylib.EndTextureMode();

                var srcRect = new Rectangle(0, 0, mainTarget.Texture.Width, -mainTarget.Texture.Height);
                if (motionBlur.Current > 0.01f)
                {
                    Raylib.BeginTextureMode(blurTarget);
                    Raylib.DrawTextureRec(mainTarget.Texture, srcRect, Vector2.Zero, Color.White);
                    Raylib.EndTextureMode();
                }

                if (passCount == 0)
                {
                    Raylib.DrawTextureRec(mainTarget.Texture, srcRect, Vector2.Zero, Color.White);
                }
                else
                {
                    Texture2D currentInput = mainTarget.Texture;
                    for (int i = 0; i < passCount; i++)
                    {
                        RenderTexture2D outRt = i % 2 == 0 ? fxPing : fxPong;
                        Raylib.BeginTextureMode(outRt);
                        Raylib.ClearBackground(new Color(0, 0, 0, 0));
                        DrawFxPass(passesScratch[i], currentInput, srcRect);
                        Raylib.EndTextureMode();

                        currentInput = outRt.Texture;
                        srcRect.Height = -Math.Abs(srcRect.Height);
                    }
                    Raylib.DrawTextureRec(currentInput, srcRect, Vector2.Zero, Color.White);
                }
            }

            // 4. Draw crisp UI elements ON TOP of the blur
            DrawHud();
            DrawCountdown();
            DrawOverlays(frameDt);

            if (!editor.IsOpen && !isGameOver && !isTransitioning && levelTimer > levelEndTime)
                BeginTransition(() => FinishLevel(false));
        }

        static void screenLayout()
        {
            centerStaffY = screenHeight / 2f - 40;
            trebleY = centerStaffY - bassClefTransition * 100f;
            bassY = centerStaffY + bassClefTransition * 100f;
            floorY = screenHeight - 120;
        }

        static float BeatPulseAt(float t)
        {
            double b = chart.BeatPosition(t);
            float frac = (float)(b - Math.Floor(b));
            return MathF.Pow(1f - frac, 3f);
        }

        static void UpdateLevelMusic(bool running, float dt)
        {
            if (!hasLevelMusic) return;
            bool playAllowed = running && !(isPracticeRun && practiceBackingMode != PracticeBackingMode.Groove);
            float songPos = levelTimer - audioSyncOffset;

            if (playAllowed && !musicStarted && songPos >= 0f)
            {
                Raylib.SetMusicVolume(levelMusic, masterVolume);
                Raylib.PlayMusicStream(levelMusic);
                if (songPos > 0.03f) Raylib.SeekMusicStream(levelMusic, songPos);
                musicStarted = true;
                musicPaused = false;
            }
            if (!musicStarted) return;

            if (!playAllowed && !musicPaused) { Raylib.PauseMusicStream(levelMusic); musicPaused = true; }
            else if (playAllowed && musicPaused) { Raylib.ResumeMusicStream(levelMusic); musicPaused = false; }

            Raylib.SetMusicVolume(levelMusic, masterVolume);
            Raylib.UpdateMusicStream(levelMusic);

            if (playAllowed && Raylib.IsMusicStreamPlaying(levelMusic))
            {
                float audioTime = Raylib.GetMusicTimePlayed(levelMusic) + audioSyncOffset - AvLatency;
                float drift = audioTime - levelTimer;
                // Always ease toward the audio clock (it advances in ~10 ms steps, so this also smooths it). The old
                // 25 ms dead zone let the game clock sit up to 25 ms away from the music indefinitely.
                if (Math.Abs(drift) > 0.35f) levelTimer = audioTime;
                else levelTimer += drift * Math.Min(1f, dt * 3f);
            }
        }

        // =====================================================================
        //  Input
        // =====================================================================
        static void DrainInput()
        {
            while (MidiInput.Queue.TryDequeue(out var e))
                if (e.pressed) heldMidiPitches.Add(e.pitch); else heldMidiPitches.Remove(e.pitch);
            heldLaptopPitches.Clear();
            Array.Clear(laptopHeldPitch);
            RefreshHeld();
        }

        static void RefreshHeld()
        {
            heldPitches.Clear();
            heldPitches.UnionWith(heldMidiPitches);
            heldPitches.UnionWith(heldLaptopPitches);
            heldPitches.UnionWith(autoHeld);

            // Zero-allocation dictionary cleanup
            keysToRemove.Clear();
            foreach (int p in keyHand.Keys) 
                if (!heldPitches.Contains(p)) keysToRemove.Add(p);
            foreach (int p in keysToRemove) keyHand.Remove(p);

            keysToRemove.Clear();
            foreach (int p in keyPressTime.Keys) 
                if (!heldPitches.Contains(p)) keysToRemove.Add(p);
            foreach (int p in keysToRemove) keyPressTime.Remove(p);

            foreach (int p in heldPitches)
            {
                keyPressTime.TryAdd(p, levelTimer);
                if (!keyHand.TryGetValue(p, out bool hand))
                {
                    // Not assigned yet (pressed before any chord was in range): try again now
                    var chosen = ChooseHand(p);
                    if (chosen.HasValue) keyHand[p] = chosen.Value;
                    continue;
                }
                // Correct an obvious mistake: the key isn't in its hand's chord but is in the other hand's
                int pc = p % 12;
                var mine = ActiveZone(hand);
                var other = ActiveZone(!hand);
                if (other != null && other.PitchClasses.Contains(pc) && (mine == null || !mine.PitchClasses.Contains(pc)))
                    keyHand[p] = !hand;
            }
        }

        /// <summary>
        /// Decides which hand a newly pressed key belongs to, or null if it can't tell yet (no chord in range).
        ///  1. Only one hand has a chord: that hand, if the note is in it.
        ///  2. Only one of the two chords contains the note: that hand.
        ///  3. Both contain it (shared notes, e.g. C in the bass and C major on top): compare with the keys each hand
        ///     is already holding - below the right hand's lowest note is left hand, above the left hand's highest is right.
        ///  4. Nothing held: the hand whose chord is just starting and hasn't been struck yet, then middle C.
        /// </summary>
        static bool? ChooseHand(int pitch)
        {
            int pc = pitch % 12;
            var bass = ActiveZone(true);
            var treble = ActiveZone(false);
            if (bass == null && treble == null) return null;
            if (treble == null) return bass!.PitchClasses.Contains(pc) ? true : null;
            if (bass == null) return treble.PitchClasses.Contains(pc) ? false : null;

            bool inBass = bass.PitchClasses.Contains(pc), inTreble = treble.PitchClasses.Contains(pc);
            if (inBass != inTreble) return inBass;
            if (!inBass) return pitch < 60;   // in neither: a wrong note, so it doesn't matter much

            int? highestLeft = null, lowestRight = null;
            foreach (var (p, isBass) in keyHand)
            {
                if (p == pitch) continue;
                if (isBass) highestLeft = Math.Max(highestLeft ?? int.MinValue, p);
                else lowestRight = Math.Min(lowestRight ?? int.MaxValue, p);
            }
            if (highestLeft.HasValue && lowestRight.HasValue) return pitch * 2 < highestLeft.Value + lowestRight.Value;
            if (lowestRight.HasValue) return pitch < lowestRight.Value;
            if (highestLeft.HasValue) return pitch <= highestLeft.Value;

            bool bassFresh = !bass.HasStruck && Math.Abs(bass.StartTime - levelTimer) <= HitWindow;
            bool trebleFresh = !treble.HasStruck && Math.Abs(treble.StartTime - levelTimer) <= HitWindow;
            if (bassFresh != trebleFresh) return bassFresh;
            return pitch < 60;
        }

        static void HandleInput()
        {
            heldLaptopPitches.Clear();

            while (MidiInput.Queue.TryDequeue(out var e))
            {
                if (e.pressed) { heldMidiPitches.Add(e.pitch); OnNotePressed(e.pitch); }
                else heldMidiPitches.Remove(e.pitch);
            }

            if (!editor.WantsKeyboard)
            {
                int octShift = LaptopOctaveOffset();
                for (int i = 0; i < LaptopKeys.Length; i++)
                {
                    var (key, basePitch) = LaptopKeys[i];
                    if (Raylib.IsKeyPressed(key))
                    {
                        int pitched = Math.Clamp(basePitch + octShift, 21, 108);
                        laptopHeldPitch[i] = pitched;
                        heldLaptopPitches.Add(pitched);
                        OnNotePressed(pitched);
                    }
                    else if (Raylib.IsKeyDown(key))
                    {
                        if (laptopHeldPitch[i] == 0)
                            laptopHeldPitch[i] = Math.Clamp(basePitch + octShift, 21, 108);
                        heldLaptopPitches.Add(laptopHeldPitch[i]);
                    }
                    else
                    {
                        laptopHeldPitch[i] = 0;
                    }
                }

#if DEV_TOOLS
                // Spacebar hits whatever note is closest (handy for testing timing)
                if (!editor.IsOpen && Raylib.IsKeyPressed(KeyboardKey.Space))
                {
                    var note = ClosestNote(_ => true);
                    if (note != null) HitNote(note);
                }
#endif
            }

            if (autoplay) Autoplay();
            RefreshHeld();
        }

        static void Autoplay()
        {
            foreach (var s in chart.Symbols)
            {
                if (s.TimeSeconds > levelTimer + 0.02f) break;
                if (s.IsPlayable && !s.IsHit && !s.IsMissed && !s.Skipped && s.TimeSeconds <= levelTimer) HitNote(s);
            }

            // Chords: press the keys at the start of each zone and let go just before it ends, exactly like a player,
            // so autoplay goes through the same input code (hand assignment, striking, holding).
            // Reused set/list so this per-frame pass never allocates.
            autoWantScratch.Clear();
            foreach (var z in chart.Zones)
                if (levelTimer >= z.StartTime && levelTimer < z.EndTime - 0.05f)
                    foreach (int pc in z.PitchClasses) autoWantScratch.Add((z.IsBass ? 48 : 72) + pc);   // left hand low, right hand high
            autoReleaseScratch.Clear();
            foreach (int p in autoHeld)
                if (!autoWantScratch.Contains(p)) autoReleaseScratch.Add(p);
            foreach (int p in autoReleaseScratch) autoHeld.Remove(p);
            foreach (int p in autoWantScratch)
                if (autoHeld.Add(p))
                {
                    keyHand[p] = p < 60;   // autoplay knows which hand it's using
                    OnNotePressed(p);
                }
        }

        static int closestNotePitchFilter;
        static readonly Func<MusicSymbol, bool> MatchesPitchFilter = s => s.MidiPitch == closestNotePitchFilter;

        static MusicSymbol? ClosestNote(Func<MusicSymbol, bool> match)
        {
            MusicSymbol? best = null;
            float bestDiff = HitWindow;
            foreach (var s in chart.Symbols)
            {
                if (s.TimeSeconds > levelTimer + HitWindow) break;
                if (!s.IsPlayable || s.IsHit || s.IsMissed || s.Skipped) continue;
                float diff = Math.Abs(s.TimeSeconds - levelTimer);
                if (diff <= bestDiff && match(s)) { best = s; bestDiff = diff; }
            }
            return best;
        }

        // =====================================================================
        //  Two-handed chord zones
        // =====================================================================

        /// <summary>
        /// The zone each hand should be playing right now: the most recent zone that has started (or is about to,
        /// within the hit window) and hasn't finished. Taking the most recent one matters for back-to-back chords,
        /// where the previous zone is still inside its end window when the next one begins.
        /// </summary>
        static CompingZone? ActiveZone(bool bass)
        {
            CompingZone? best = null;
            foreach (var z in chart.Zones)
            {
                if (z.IsBass != bass) continue;
                if (levelTimer < z.StartTime - HitWindow || levelTimer > z.EndTime) continue;
                if (best == null || z.StartTime > best.StartTime) best = z;
            }
            return best;
        }

        static void OnNotePressed(int pitch)
        {
            bool hitSomething = false;

            // --- FIXED: Always check exact standard notes FIRST! ---
            // (set a field instead of capturing `pitch` in a lambda: that allocated a closure on every keypress)
            closestNotePitchFilter = pitch;
            var note = ClosestNote(MatchesPitchFilter);
            if (note != null) 
            { 
                HitNote(note); 
                hitSomething = true; 
            }

            // --- Check Chord Zones ---
            // Include the key being pressed: it isn't in heldPitches until the end of this frame.
            int pc = pitch % 12;
            keyPressTime[pitch] = levelTimer;
            if (!keyHand.TryGetValue(pitch, out bool isBassHand))
            {
                var chosen = ChooseHand(pitch);
                if (chosen.HasValue) keyHand[pitch] = chosen.Value;
                isBassHand = chosen ?? pitch < 60;
            }

            // Strike that hand's chord. If it doesn't contain the note, try the other hand's.
            var zone = StrikeableZone(isBassHand, pc) ?? StrikeableZone(!isBassHand, pc);
            if (zone != null)
            {
                StrikeZone(zone, Math.Abs(zone.StartTime - levelTimer));
                hitSomething = true;
            }

            if (hitSomething) return;

            if (ActiveFreestyleAt(levelTimer) != null)
            {
                TryScoreFreestyleNote(pitch);
                return;
            }

            // Wrong notes are forgiven anywhere near a chord zone (freestyle).
            bool nearZone = false;
            foreach (var z in chart.Zones)
            {
                if (levelTimer >= z.StartTime - HitWindow && levelTimer <= z.EndTime + HitWindow)
                {
                    nearZone = true;
                    break;
                }
            }
            if (!nearZone)
            {
                RecordStoryWrongKey(pitch);

                var missed = ClosestNote(_ => true);
                if (missed != null)
                {
                    missed.IsMissed = true;
                    foreach (var tail in missed.TiedTails) tail.IsMissed = true;
                    RecordStorySymbolOutcome(missed, Judgement.Miss);
                    Damage(4f);
                }

                Register(Judgement.Miss, 0, 0, "WRONG KEY");
            }
        }

        // =====================================================================
        //  Judging
        // =====================================================================
        static Judgement Grade(float diff) => diff <= PerfectWindow ? Judgement.Perfect : diff <= GoodWindow ? Judgement.Good : Judgement.Okay;

        static readonly int[] HitPoints = { 300, 100, 50 };
        static readonly float[] HitHeal = { 8f, 5f, 2f };
        static string JudgementLabel(Judgement j) => j switch
        {
            Judgement.Perfect => "PERFECT",
            Judgement.Good => "GOOD",
            Judgement.Okay => "OKAY",
            _ => "MISS"
        };

        static void HitNote(MusicSymbol note)
        {
            float diff = Math.Abs(note.TimeSeconds - levelTimer);
            var j = Grade(diff);
            note.IsHit = true;
            foreach (var tail in note.TiedTails) tail.IsHit = true;
            // Static tables: these were re-allocated on every note hit
            Register(j, HitPoints[(int)j], HitHeal[(int)j], JudgementLabel(j));
            RecordStorySymbolOutcome(note, j);

            // Effects at the note and on the enemy it belonged to
            Color c = Theme.For(j);
            var notePos = new Vector2(hitZoneX, NoteY(note));
            Fx.Burst(notePos, c, j == Judgement.Perfect ? 22 : 14, 700, 8);
            Fx.Ring(notePos, c, 20, 90, 0.35f, 8);
            hitZoneFlash = 1f; hitZoneFlashColor = c;

            if (!note.EnemyResolved)
            {
                bool useBass = BassHand(note.OnBassStaff);
                KillEnemy(
                    () => new Vector2(VisibleEnemyX(EnemyX(note.TimeSeconds, note.OnBassStaff), useBass), EnemyY(note) - 24),
                    c,
                    1f,
                    useBass,
                    () => note.EnemyResolved = true
                );
            }
        }

        static CompingZone? StrikeableZone(bool bass, int pc)
        {
            foreach (var z in chart.Zones)
                if (z.IsBass == bass && !z.HasStruck && !z.MissedInitialStrike &&
                    Math.Abs(z.StartTime - levelTimer) <= HitWindow && z.PitchClasses.Contains(pc))
                    return z;
            return null;
        }

        static void StrikeZone(CompingZone zone, float diff)
        {
            zone.HasStruck = true;
            zone.InitialStrikeDiff = diff;
            zone.StrikeFlashTimer = 0.6f;
            Color c = Theme.For(Grade(diff));
            hitZoneFlash = 1f; hitZoneFlashColor = c;
            Fx.Ring(new Vector2(hitZoneX, (zone.IsBass ? bassY : trebleY) + 4 * StepSpacing), c, 40, 220, 0.45f, 12);
            if (!zone.EnemyResolved)
            {
                KillEnemy(
                    () => new Vector2(ZoneEnemyX(zone), floorY - 46), 
                    c, 
                    1.8f, 
                    BassHand(zone.IsBass), 
                    () => zone.EnemyResolved = true
                );
            }
        }

        /// <summary>
        /// The pink character handles the bass stave, but only while it's on screen (bass clef showing).
        /// On a single stave, the blue character plays everything.
        /// </summary>
        static bool BassHand(bool onBassStaff) => onBassStaff && bassClefTransition > 0.5f;

        static float PinkX => hitZoneX - 150;

        static void TriggerExplosion(Vector2 pos, Color c, float size, bool bassHand)
        {
            Fx.Burst(pos, c, (int)(18 * size), 650 * size, 9 * size, 0.6f, 900);
            Fx.Burst(pos, Color.White, (int)(8 * size), 400, 5, 0.4f);
            Fx.Ring(pos, c, 10, 70 * size, 0.3f, 6);
        }

        static void KillEnemy(Func<Vector2> getTargetPos, Color c, float size, bool isBass, Action resolveEnemy)
        {
            var profile = CharacterRoster[isBass ? activeBassChar : activeTrebleChar];
            if (isBass) pinkAttackTimer = 0.18f; else attackTimer = 0.18f;

            if (profile.Projectile == ProjectileType.Slash)
            {
                // Instant Hit
                Vector2 targetPos = getTargetPos();
                TriggerExplosion(targetPos, c, size, isBass);
                resolveEnemy(); // Marks EnemyResolved = true instantly
                
                float startX = isBass ? PinkX + 18 : hitZoneX + 18;
                slashes.Add((new Vector2(startX, floorY - 30), targetPos, 0.14f, c));
            }
            else if (profile.Projectile == ProjectileType.Orb)
            {
                // Delayed Projectile Hit
                float startX = isBass ? PinkX + 18 : hitZoneX + 18;
                float startY = floorY - 70;
                
                activeProjectiles.Add(new ActiveProjectile {
                    StartPos = new Vector2(startX, startY),
                    GetTargetPos = getTargetPos,
                    TotalTime = profile.HitDelay,
                    Timer = profile.HitDelay,
                    Type = profile.Projectile,
                    Tint = c,
                    Size = size,
                    IsBass = isBass,
                    OnHit = resolveEnemy // Only marks EnemyResolved = true when the timer hits 0
                });
            }
        }

        static void Register(Judgement j, int points, float heal, string label)
        {
            judgeCounts[(int)j]++;
            accuracyCount++;
            accuracySum += j switch { Judgement.Perfect => 1f, Judgement.Good => 1f / 3f, Judgement.Okay => 1f / 6f, _ => 0f };

            if (j == Judgement.Miss)
            {
                BreakCombo();
            }
            else
            {
                score += points;
                combo++;
                maxCombo = Math.Max(maxCombo, combo);
                comboPop = 1f;
                health = Math.Min(MaxHealth, health + heal);
                if (combo % 50 == 0) { edgeFlash = 1f; Fx.Ring(new Vector2(110, screenHeight - 60), Theme.Accent, 30, 260, 0.6f, 10); }
            }
            ShowJudgement(label, Theme.For(j));
        }

        static void BreakCombo()
        {
            if (combo >= 10) { comboBreakTimer = 0.5f; Fx.Shake(6); }
            combo = 0;
        }

        static void ShowJudgement(string text, Color color)
        {
            judgementText = text;
            judgementColor = color;
            judgementTimer = JudgementDuration;
        }

        static void Damage(float amount)
        {
            if (editor.IsOpen || autoplay || isPracticeRun) return;   // no-fail in editor, autoplay, or practice
            health -= amount;
            if (health <= 0f && !isGameOver)
            {
                health = 0f;
                isGameOver = true;
                overlayAlpha = 0f;
                CompleteStoryRun(failed: true);
                Fx.Shake(16);
            }
        }

        static void Hurt(bool bassHand = false)
        {
            if (bassHand) pinkHurtTimer = 0.35f; else hurtTimer = 0.35f;
            Fx.Shake(8);
            Fx.Burst(new Vector2(bassHand ? PinkX : hitZoneX, floorY - 25), Theme.Miss, 12, 400, 6, 0.4f);
        }

        // =====================================================================
        //  Timeline
        // =====================================================================
        static void TriggerDueEvents()
        {
            foreach (var e in level.Events)
            {
                if (e.HasTriggered) continue;
                if (levelTimer < e.Data.TimeSeconds) break;   // events are sorted by time
                e.HasTriggered = true;
                TriggerEvent(e.Data);
            }
        }

        /// <summary>
        /// Effects for a guide switching on or off, as set on the event (Shake / Particle burst / Ring flash). Events
        /// without them keep the original behaviour: a shake and a burst when the guide switches off, nothing when on.
        /// Never plays while the editor is replaying events to reach the playhead.
        /// </summary>
        static void PlayGuideToggleFx(LevelEvent e, bool nowOn, float lineY)
        {
            if (replayingEvents) return;
            float shake = e.GuideShake ?? (nowOn ? 0f : 12f);
            bool burst = e.GuideBurst ?? !nowOn;
            bool flash = e.GuideFlash ?? false;
            Color col = nowOn ? Theme.Perfect : Theme.Miss;
            if (shake > 0f) Fx.Shake(shake);
            if (burst)
                for (int i = 0; i < 6; i++)
                    Fx.Burst(new Vector2(hitZoneX + 120 + i * 180, lineY), col, 14, 450, 6);
            if (flash)
            {
                Fx.Ring(new Vector2(hitZoneX, lineY), col, 20f, 220f, 0.45f, 6f);
                Fx.Ring(new Vector2(hitZoneX, lineY), Color.White, 10f, 140f, 0.3f, 3f);
            }
        }

        static ColorTracker? FindColorTarget(LevelEvent e)
        {
            string target = (e.Target ?? "Background").Trim().ToLowerInvariant();
            switch (target)
            {
                case "background": return bgColor;
                case "stave": case "staff": return staveColor;
                case "notes": return noteColor;
                case "floor": return floorColor;
                case "note":
                    if (!e.TargetBar.HasValue) return noteColor;
                    var note = chart.Symbols.FirstOrDefault(n => !n.IsRest && Math.Abs(n.TimeSeconds - e.TargetTimeSeconds) < 0.02f &&
                                                                 (!e.TargetStaffStep.HasValue || n.TrebleStep == e.TargetStaffStep.Value));
                    if (note == null) return null;
                    return note.CustomColor ??= new ColorTracker(noteColor.Current);
                case "decoration":
                    var dec = level.Decorations.FirstOrDefault(d => d.ID == e.TargetID);
                    if (dec == null) return null;
                    return dec.CustomColor ??= new ColorTracker(dec.Tint);
                default: return null;
            }
        }

        static void TriggerEvent(LevelEvent e)
        {
            if (!EventAppliesToCurrentDifficulty(e)) return;

            switch (e.EventType)
            {
                case "ToggleBassClef":
                    bassClefTarget = e.ToggleState ?? false;
                    break;
                case "ToggleStaveBackdrop":
                    staveBackdropTarget = e.ToggleState ?? false;
                    break;
                case "ToggleKeyHints":
                    keyHintsTarget = e.ToggleState ?? true;
                    break;
                case "ToggleLowNoteGuide":
                {
                    bool wasOn = lowNoteGuideTarget;
                    lowNoteGuideTarget = e.ToggleState ?? false;
                    if (wasOn != lowNoteGuideTarget) PlayGuideToggleFx(e, lowNoteGuideTarget, trebleY + 10 * StepSpacing);
                    break;
                }
                case "ToggleHighNoteGuide":
                {
                    bool wasOn = highNoteGuideTarget;
                    highNoteGuideTarget = e.ToggleState ?? false;
                    if (wasOn != highNoteGuideTarget) PlayGuideToggleFx(e, highNoteGuideTarget, trebleY - 2 * StepSpacing);
                    break;
                }
                case "AnimateEffect":
                case "PulseEffect":
                    if (e.EffectName == "Motion Blur") 
                    {
                        float intensity = Math.Clamp(e.Intensity ?? 1f, 0f, 0.95f); 
                        if (e.EventType == "PulseEffect") motionBlur.Pulse(intensity, e.TimeSeconds, e.FadeInSec, e.HoldSec, e.FadeOutSec);
                        else motionBlur.AnimateTo(intensity, e.TimeSeconds, e.Duration);
                    }
                    else if (e.EffectName == "God Rays") 
                    {
                        float intensity = Math.Clamp(e.Intensity ?? 1f, 0f, 2.0f);
                        float angle = e.Angle ?? 0f;
                        
                        if (e.EventType == "PulseEffect") 
                        {
                            // Snap the angle instantly (0s duration) so it stays perfectly still while intensity pulses
                            godRayAngle.AnimateTo(angle, e.TimeSeconds, 0f);
                            godRays.Pulse(intensity, e.TimeSeconds, e.FadeInSec, e.HoldSec, e.FadeOutSec);
                        }
                        else 
                        {
                            // If you use the 'Set' tool, this will smoothly sweep the angle and intensity over the duration!
                            godRayAngle.AnimateTo(angle, e.TimeSeconds, e.Duration);
                            godRays.AnimateTo(intensity, e.TimeSeconds, e.Duration);
                        }
                    }
                    else if (e.EffectName == "Chromatic Aberration")
                    {
                        float intensity = Math.Clamp(e.Intensity ?? 1f, 0f, 1.0f);
                        if (e.EventType == "PulseEffect") chromatic.Pulse(intensity, e.TimeSeconds, e.FadeInSec, e.HoldSec, e.FadeOutSec);
                        else chromatic.AnimateTo(intensity, e.TimeSeconds, e.Duration);
                    }
                    else if (e.EffectName == "Pixelation")
                    {
                        float intensity = Math.Clamp(e.Intensity ?? 1f, 0f, 1.0f);
                        if (e.EventType == "PulseEffect") pixelation.Pulse(intensity, e.TimeSeconds, e.FadeInSec, e.HoldSec, e.FadeOutSec);
                        else pixelation.AnimateTo(intensity, e.TimeSeconds, e.Duration);
                    }
                    else if (e.EffectName == "Color Filter")
                    {
                        float intensity = Math.Clamp(e.Intensity ?? 1f, 0f, 1.0f);
                        activeFilterMode = e.FilterMode ?? 0; // Defaults to Grayscale if null
                        
                        if (e.EventType == "PulseEffect") colorFilter.Pulse(intensity, e.TimeSeconds, e.FadeInSec, e.HoldSec, e.FadeOutSec);
                        else colorFilter.AnimateTo(intensity, e.TimeSeconds, e.Duration);
                    }
                    else if (e.EffectName == "Bloom")
                    {
                        float intensity = Math.Clamp(e.Intensity ?? 1f, 0f, 2.0f);
                        if (e.EventType == "PulseEffect") bloom.Pulse(intensity, e.TimeSeconds, e.FadeInSec, e.HoldSec, e.FadeOutSec);
                        else bloom.AnimateTo(intensity, e.TimeSeconds, e.Duration);
                    }
                    else if (e.EffectName == "Radial Ripple")
                    {
                        float intensity = Math.Clamp(e.Intensity ?? 1f, 0f, 2.0f);
                        float angle = e.Angle ?? 0f;
                        if (e.EventType == "PulseEffect")
                        {
                            rippleAngle.AnimateTo(angle, e.TimeSeconds, 0f);
                            ripple.Pulse(intensity, e.TimeSeconds, e.FadeInSec, e.HoldSec, e.FadeOutSec);
                        }
                        else
                        {
                            rippleAngle.AnimateTo(angle, e.TimeSeconds, e.Duration);
                            ripple.AnimateTo(intensity, e.TimeSeconds, e.Duration);
                        }
                    }
                    break;
                case "AnimateColor":
                case "PulseColor":
                    var tracker = FindColorTarget(e);
                    if (tracker == null) break;
                    var color = ResolveColor(e.ColorHex, Color.White);
                    bool isLightBg = TryNormalizeDynamicColor(e.ColorHex, out string normTok) && normTok == "Light Background";
                    string? dynToken = IsDynamicColor(e.ColorHex) && !(tracker == bgColor && isLightBg) ? e.ColorHex : null;
                    bool additive = e.IsAdditive ?? false;
                    if (e.EventType == "PulseColor") tracker.Pulse(color, e.TimeSeconds, e.FadeInSec, e.HoldSec, e.FadeOutSec, additive, dynToken);
                    else tracker.AnimateTo(color, e.TimeSeconds, e.Duration, additive, dynToken);
                    break;
                case "AnimateDecoration":
                    var d = level.Decorations.FirstOrDefault(x => x.ID == (e.TargetID ?? e.ID));
                    if (d == null) break;
                    if (e.IsAdditive.HasValue) d.IsAdditive = e.IsAdditive.Value;
                    d.IsAnimating = true;
                    d.AnimStartTime = e.TimeSeconds;
                    d.AnimDuration = Math.Max(0.01f, e.Duration);
                    d.StartXOffset = d.XOffset; d.StartYOffset = d.YOffset;
                    d.StartScale = d.Scale; d.StartRot = d.Rotation; d.StartColor = d.Tint;
                    d.TargetXOffset = e.XOffset ?? d.XOffset;
                    d.TargetYOffset = e.YOffset ?? d.YOffset;
                    d.TargetScale = e.Scale ?? d.Scale;
                    d.TargetRot = e.Rotation ?? d.Rotation;
                    if (!string.IsNullOrWhiteSpace(e.ColorHex)) d.ColorHex = e.ColorHex;
                    d.TargetColor = ResolveColor(e.ColorHex, d.Tint);
                    break;
            }
        }

        static void UpdateNotesAndZones(float dt)
        {
            // Missed notes
            foreach (var s in chart.Symbols)
            {
                if (s.TimeSeconds > levelTimer) break;
                if (!s.IsPlayable || s.IsHit || s.IsMissed || s.Skipped) continue;
                if (levelTimer > s.TimeSeconds + HitWindow)
                {
                    s.IsMissed = true;
                    foreach (var tail in s.TiedTails) tail.IsMissed = true;
                    Register(Judgement.Miss, 0, 0, "MISS");
                    RecordStorySymbolOutcome(s, Judgement.Miss);
                    Damage(4f);
                }
            }

            // Chord zones: split the held notes between the hands, then check each zone against its own hand.
            twoHandedNow = ActiveZone(true) != null && ActiveZone(false) != null;
            trebleHeldClasses.Clear(); bassHeldClasses.Clear();
            foreach (var (p, isBass) in keyHand) (isBass ? bassHeldClasses : trebleHeldClasses).Add(p % 12);

            foreach (var z in chart.Zones)
            {
                var handClasses = z.IsBass ? bassHeldClasses : trebleHeldClasses;
                int required = Math.Min(z.PitchClasses.Count, 2);
                int matches = 0;
                foreach (int pc in z.PitchClasses)
                    if (handClasses.Contains(pc)) matches++;
                float duration = z.EndTime - z.StartTime;

                // Keys pressed a little too early (before the hit window) still strike the chord when it starts, but
                // only keys pressed for THIS chord. Keys still held from the previous chord don't count.
                if (!z.HasStruck && !z.MissedInitialStrike && levelTimer >= z.StartTime)
                {
                    int fresh = 0; float earliest = z.StartTime;
                    foreach (var (p, isBass) in keyHand)
                        if (isBass == z.IsBass && z.PitchClasses.Contains(p % 12) && keyPressTime.TryGetValue(p, out float pt) && pt >= z.StartTime - 0.5f)
                        { fresh++; earliest = Math.Min(earliest, pt); }
                    if (fresh >= required) StrikeZone(z, z.StartTime - earliest);
                }

                if (!z.HasStruck && !z.MissedInitialStrike && levelTimer > z.StartTime + HitWindow)
                {
                    z.MissedInitialStrike = true;
                    Damage(4f);
                }

                // Holding only counts once the chord has been struck, so keys left down from the previous chord
                // (or through a rest) can't fill the bar on their own. Notes shared with the previous chord are fine
                // to keep holding once you've struck this one.
                z.IsBeingHeld = z.HasStruck && levelTimer >= z.StartTime && levelTimer <= z.EndTime && matches >= required;
                if (z.IsBeingHeld) z.AccumulatedHoldTime += dt;
                if (z.StrikeFlashTimer > 0) z.StrikeFlashTimer -= dt;

                if (levelTimer > z.EndTime && !z.IsScored)
                {
                    z.IsScored = true;
                    float required_hold = duration * 0.3f;
                    if (z.MissedInitialStrike || z.AccumulatedHoldTime < required_hold)
                    {
                        Register(Judgement.Miss, 0, 0, "MISSED CHORD");
                        RecordStoryZoneOutcome(z, Judgement.Miss);
                        Damage(10f);
                        if (!z.EnemyResolved)
                        {
                            z.EnemyResolved = true;
                            bool useBass = BassHand(z.IsBass);
                            Color zoneTint = z.IsBass ? new Color(255, 170, 225, 255) : new Color(190, 220, 255, 255);
                            SpawnEnemyLunge(ZoneEnemyX(z), floorY, 1.6f, zoneTint, EnemyFamily.Default, 0, z.StartTime * 3f, useBass);
                            Hurt(useBass);
                        }
                    }
                    else
                    {
                        var j = Grade(z.InitialStrikeDiff);
                        int[] points = { 500, 200, 100 };
                        float[] heal = { 15f, 8f, 4f };
                        Register(j, points[(int)j], heal[(int)j], j.ToString().ToUpper() + " CHORD");
                        RecordStoryZoneOutcome(z, j);
                    }
                }
            }

            foreach (var s in chart.Symbols)
            {
                if (s.TimeSeconds > levelTimer) break;
                if (!s.IsMissed || s.EnemyResolved) continue;

                bool useBass = BassHand(s.OnBassStaff);
                float strikeX = (useBass ? PinkX : hitZoneX) + 56f;
                float ex = EnemyX(s.TimeSeconds, s.OnBassStaff);
                if (ex <= strikeX)
                {
                    s.EnemyResolved = true;
                    if (ActiveFreestyleAt(levelTimer) == null)
                    {
                        var (fam, acc) = GetEnemyVisual(s);
                        Color baseTint = useBass ? new Color(255, 190, 235, 255) : Color.White;
                        SpawnEnemyLunge(ex, EnemyY(s), 1f, baseTint, fam, acc, s.TimeSeconds * 5f, useBass);
                        Hurt(useBass);
                    }
                }
            }
        }

        static void TickFeedback(float dt)
        {
            judgementTimer = Math.Max(0, judgementTimer - dt);
            comboPop = Math.Max(0, comboPop - dt * 6f);
            comboBreakTimer = Math.Max(0, comboBreakTimer - dt);
            hitZoneFlash = Math.Max(0, hitZoneFlash - dt * 5f);
            edgeFlash = Math.Max(0, edgeFlash - dt * 2.5f);
            attackTimer = Math.Max(0, attackTimer - dt);
            hurtTimer = Math.Max(0, hurtTimer - dt);
            pinkAttackTimer = Math.Max(0, pinkAttackTimer - dt);
            pinkHurtTimer = Math.Max(0, pinkHurtTimer - dt);
            freestyleBannerTimer = Math.Max(0, freestyleBannerTimer - dt);
            foreach (var f in chart.Freestyles)
                f.RunCooldownTimer = Math.Max(0, f.RunCooldownTimer - dt);
            
            // Loop 1: Tehilo's instant slashes
            for (int i = slashes.Count - 1; i >= 0; i--)
            {
                var s = slashes[i];
                s.life -= dt;
                if (s.life <= 0) slashes.RemoveAt(i); else slashes[i] = s;
            }

            // Loop 2: Elyra's delayed orbs
            for (int i = activeProjectiles.Count - 1; i >= 0; i--)
            {
                var p = activeProjectiles[i];
                p.Timer -= dt;
                if (p.Timer <= 0)
                {
                    TriggerExplosion(p.GetTargetPos(), p.Tint, p.Size, p.IsBass);
                    p.OnHit(); 
                    activeProjectiles.RemoveAt(i);
                }
            }

            // Loop 3: Missed-enemy lunges
            for (int i = enemyLunges.Count - 1; i >= 0; i--)
            {
                var l = enemyLunges[i];
                l.Timer -= dt;
                if (l.Timer <= 0f) enemyLunges.RemoveAt(i);
                else enemyLunges[i] = l;
            }
        }

        // =====================================================================
        //  Geometry helpers
        // =====================================================================
        static float NoteX(float t) => hitZoneX + (float)(chart.BeatPosition(t) - chart.BeatPosition(levelTimer)) * PixelsPerBeat;
        /// <summary>Bass and treble zones that start together get their enemies side by side instead of stacked.</summary>
        static float EnemyX(float t, bool isBass) 
        {
            bool useBassFighter = BassHand(isBass);
            float offset = CharacterRoster[useBassFighter ? activeBassChar : activeTrebleChar].CombatOffset;
            float baseX = useBassFighter ? PinkX : hitZoneX;
            
            return baseX + offset + (float)(chart.BeatPosition(t) - chart.BeatPosition(levelTimer)) * PixelsPerBeat * EnemySpeedMultiplier;
        }
        
        static float ZoneEnemyX(CompingZone z) => EnemyX(z.StartTime, z.IsBass) + (z.IsBass ? 56f : 0f);
        static float EnemyY(MusicSymbol s) =>
            GetEnemyVisual(s).family == EnemyFamily.C ? floorY : floorY - (s.MidiPitch % 12) * 4f;
        static float BassBlend(MusicSymbol s) => s.OnBassStaff ? bassClefTransition : 0f;
        static float NoteY(MusicSymbol s) => StaffY(s.TrebleStep, s.BassStep);

        /// <summary>
        /// Height of a note on screen, from its treble and bass staff steps.
        ///
        /// One stave: everything uses the treble stave (with ledger lines), as before.
        /// Two staves (grand stave): the height depends only on the pitch, not on which stave the note came from.
        /// E4 and up sit on the treble lines, A3 and down on the bass lines, and the three notes in between
        /// (D4, C4, B3) are spread evenly across the gap, so middle C is exactly halfway between the staves and
        /// no ledger lines are needed there. A bass note above middle C moves up into the gap or onto the treble
        /// stave, and a treble note below it moves down, so everything lines up with the lines already there.
        /// </summary>
        static float StaffY(int trebleStep, int bassStep)
        {
            float single = trebleY + trebleStep * StepSpacing;
            if (bassClefTransition <= 0.001f) return single;

            float trebleBottom = trebleY + 8 * StepSpacing;   // E4 line
            float grand;
            if (trebleStep <= 8) grand = trebleY + trebleStep * StepSpacing;            // E4 and above
            else if (bassStep >= 0) grand = bassY + bassStep * StepSpacing;             // A3 and below
            else grand = trebleBottom + (trebleStep - 8) / 4f * (bassY - trebleBottom); // D4, C4, B3 in the gap
            return Lerp(single, grand, bassClefTransition);
        }

        /// <summary>
        /// Draws the ledger lines a note needs. On the grand stave, only above the treble stave, below the bass
        /// stave, or middle C's own line in the gap (D4 and B3 don't get one).
        /// </summary>
        static void DrawLedgerLines(float x, float halfWidth, int trebleStep, int bassStep, Color col)
        {
            bool grand = bassClefTransition >= 0.5f;
            for (int l = -2; l >= trebleStep; l -= 2)   // above the treble stave
                Raylib.DrawLineEx(new Vector2(x - halfWidth, trebleY + l * StepSpacing), new Vector2(x + halfWidth, trebleY + l * StepSpacing), 2, col);
            if (grand && trebleStep == 10)   // middle C keeps its own ledger line, halfway between the staves
            {
                float cy = StaffY(10, -2);
                Raylib.DrawLineEx(new Vector2(x - halfWidth, cy), new Vector2(x + halfWidth, cy), 2, col);
            }
            if (grand)
                for (int l = 10; l <= bassStep; l += 2)   // below the bass stave
                    Raylib.DrawLineEx(new Vector2(x - halfWidth, bassY + l * StepSpacing), new Vector2(x + halfWidth, bassY + l * StepSpacing), 2, col);
            else
                for (int l = 10; l <= trebleStep; l += 2)   // below the treble stave
                    Raylib.DrawLineEx(new Vector2(x - halfWidth, trebleY + l * StepSpacing), new Vector2(x + halfWidth, trebleY + l * StepSpacing), 2, col);
        }
        static float Lerp(float a, float b, float t) => a + (b - a) * t;

        /// <summary>Notes fade in at the right edge and fade out just past the hit zone.</summary>
        static int Opacity(float x)
        {
            float left = hitZoneX - 90;
            if (x <= left || x >= screenWidth) return 0;
            float a = 255f;
            if (x < hitZoneX) a = 255f * (x - left) / 90f;
            else if (x > screenWidth - 100) a = 255f * (screenWidth - x) / 100f;
            return (int)Math.Clamp(a, 0, 255);
        }

        /// <summary>Enemies shouldn't fade at the hitline, they stay solid until they fall off the far left edge.</summary>
        static int EnemyOpacity(float ex)
        {
            float left = hitZoneX - 200; // Far behind the characters
            if (ex <= left || ex >= screenWidth) return 0;
            
            float a = 255f;
            if (ex < left + 90) a = 255f * (ex - left) / 90f; // Fade out only when off-screen left
            else if (ex > screenWidth - 100) a = 255f * (screenWidth - ex) / 100f; // Standard fade in on the right
            
            return (int)Math.Clamp(a, 0, 255);
        }

        static Color Faded(Color c, float alpha01) => new(c.R, c.G, c.B, (int)Math.Clamp(c.A * alpha01, 0, 255));

        // =====================================================================
        //  Drawing
        // =====================================================================
        static void DrawBackground()
        {
            Raylib.ClearBackground(bgColor.Current);
            if (currentBackground.Id == 0) return;
            float scale = screenHeight / (float)currentBackground.Height;
            float w = currentBackground.Width * scale;
            float scroll = ((levelTimer * 100f) % w + w) % w;
            for (int i = 0; i < (int)(screenWidth / w) + 2; i++)
                Raylib.DrawTextureEx(currentBackground, new Vector2(-scroll + i * w, 0), 0f, scale, bgColor.Current);
        }

        static Color TrebleZoneTint => Char1Color;
        static Color BassZoneTint => Char2Color;

        /// <summary>
        /// Chord zones, drawn like a piano roll:
        ///  - a solid strike bar at the moment the chord should be played,
        ///  - a pill for each chord note at its stave position, labelled with its name,
        ///  - a sustain tail from each pill to the release point, which lights up as you hold it.
        /// Once struck, the pills ride along the hit line (like an osu! slider head) until the chord ends.
        /// </summary>
        /// <summary>Decoration scale of the chord tags (a ~90 px triangle).</summary>
        const float ChordTagScale = 0.48f;

        static void DrawZones(float dt)
        {
            foreach (var z in chart.Zones)
            {
                float startX = NoteX(z.StartTime), endX = NoteX(z.EndTime);
                float a = ZoneAlpha(z, startX, endX);
                if (a <= 0f) continue;

                Color tint = z.IsBass ? BassZoneTint : TrebleZoneTint;
                bool missed = z.MissedInitialStrike;
                if (missed) tint = new Color(150, 150, 165, 255);
                // Timing flash: for 0.6 s after the strike, everything in the block (box, pills, sustain lines) starts
                // in the judgement colour (blue / green / orange) and settles back to its normal colour.
                float flashK = z.StrikeFlashTimer > 0 ? Math.Clamp(z.StrikeFlashTimer / 0.6f, 0f, 1f) : 0f;
                Color flashCol = Theme.For(Grade(z.InitialStrikeDiff));
                Color strikeCol = flashK > 0 ? ColorTracker.Lerp(tint, flashCol, flashK) : tint;

                var rect = ZoneRect(z, startX, endX);
                float top = rect.Y, height = rect.Height;

                // Faint backing block so the zone still reads as one region
                Raylib.DrawRectangleRec(rect, Faded(strikeCol, a * ((z.IsBeingHeld ? 0.16f + gameBeatPulse * 0.06f : 0.09f) + 0.22f * flashK)));
                Raylib.DrawRectangleLinesEx(rect, 2 + 2 * flashK, Faded(strikeCol, a * (0.45f + 0.55f * flashK)));

                // Strike bar: exactly when to play. It brightens as it approaches the hit line.
                float approach = Math.Clamp(1f - (startX - hitZoneX) / 600f, 0f, 1f);
                if (!z.HasStruck || z.StrikeFlashTimer > 0)
                {
                    // Once struck, the flash bar stays on the hit line instead of sliding off behind it
                    if (z.HasStruck && !missed) startX = Math.Max(startX, hitZoneX);
                    var bar = new Rectangle(startX - 5, top, 10, height);
                    Raylib.DrawRectangleRec(bar, Faded(strikeCol, a * (0.55f + 0.45f * approach)));
                    if (approach > 0.6f) Raylib.DrawRectangleRec(Grow(bar, 4 + gameBeatPulse * 4), Faded(strikeCol, a * 0.25f * approach));
                    // Little arrowheads above and below pointing at the bar
                    Raylib.DrawTriangle(new Vector2(startX - 12, top - 12), new Vector2(startX, top), new Vector2(startX + 12, top - 12), Faded(strikeCol, a));
                    Raylib.DrawTriangle(new Vector2(startX + 12, top + height + 12), new Vector2(startX, top + height), new Vector2(startX - 12, top + height + 12), Faded(strikeCol, a));
                }

                // Release bar: when you can let go
                Raylib.DrawRectangleRec(new Rectangle(endX - 3 - 60, top + 8, 6, height - 16), Faded(tint, a * 0.8f));

                // Note pills and sustain tails
                bool riding = z.HasStruck && !missed && levelTimer < z.EndTime;
                startX = NoteX(z.StartTime);
                float headX = riding ? Math.Max(startX, hitZoneX) : startX;
                int? prevStep = null;   // no previous note yet
                bool shifted = false;
                foreach (var (note, label) in z.Tones)
                {
                    float y = NoteY(note);
                    int step = z.IsBass ? note.BassStep : note.TrebleStep;
                    // Notes a step apart (seconds) would overlap, so nudge every other one sideways like printed chords
                    shifted = prevStep.HasValue && Math.Abs(step - prevStep.Value) == 1 && !shifted;
                    prevStep = step;
                    float px = headX + (shifted ? 46 : 0);

                    // Sustain tail to the release point. Bright while you're holding the chord.
                    float tailEnd = Math.Max(endX - 60, px - 60);
                    Color tailCol = riding && z.IsBeingHeld ? Faded(Color.White, 0.85f) : Faded(tint, 0.6f);
                    if (flashK > 0) tailCol = ColorTracker.Lerp(tailCol, Faded(flashCol, 0.9f), flashK);
                    // A note on a stave line starts its sustain line at the block's left edge, where that stave line
                    // stops (DrawStaff cuts it inside the block), so stave line, pill and sustain line read as one line.
                    float tailStart = StaveLineOf(note, z.IsBass) >= 0 ? Math.Min(rect.X, px) : px;

                    // Defer drawing the tails so they render ON TOP of the white staff lines
                    zoneTails.Add(new ZoneTail(new Rectangle(tailStart, y - 5, Math.Max(0, tailEnd - tailStart), 10), Faded(tailCol, a)));

                    // Ledger lines for pills above or below the stave, so the position still reads as a pitch
                    DrawLedgerLines(px, 32, note.TrebleStep, note.BassStep, Faded(staveColor.Current, a));

                    // Pill with the note name
                    float pulse = riding && z.IsBeingHeld ? gameBeatPulse * 3 : 0;
                    var pill = new Rectangle(px - 27 - pulse, y - 15 - pulse * 0.5f, 54 + pulse * 2, 30 + pulse);
                    Color pillCol = riding && z.IsBeingHeld ? ColorTracker.Lerp(Color.White, flashCol, flashK) : strikeCol;
                    zonePills.Add(new ZonePill(pill, pillCol, a, label, px, y));
                }

                // Hold progress along the bottom (fills when you've held long enough)
                float len = z.EndTime - z.StartTime;
                if (len > 0 && z.AccumulatedHoldTime > 0)
                {
                    float p = Math.Clamp(z.AccumulatedHoldTime / (len * 0.3f), 0f, 1f);
                    Raylib.DrawRectangle((int)rect.X + 6, (int)(rect.Y + rect.Height - 10), (int)((rect.Width - 12) * p), 5, Faded(p >= 1 ? Theme.Good : Color.White, a));
                }

                // Chord tag above the treble zone / below the bass zone so they never collide: a triangle pointing at
                // the block with the root on it, its border showing the chord quality (ProceduralDecorations.TagEdge)
                if (startX > -50)
                {
                    float labelX = Math.Max(startX, riding ? hitZoneX : startX);
                    if (ProceduralDecorations.ParseChordName(z.ChordName, out _, out _, out _))
                    {
                        var anchor = new Vector2(labelX + 95f * ChordTagScale + 4f, z.IsBass ? rect.Y + rect.Height : rect.Y);
                        ProceduralDecorations.DrawChordTag(anchor, ChordTagScale, Faded(strikeCol, a), z.ChordName, z.IsBass);
                    }
                    else
                    {
                        float labelY = z.IsBass ? rect.Y + rect.Height + 14 : rect.Y - 58;
                        Ui.Text(z.ChordName, labelX - 10, labelY, 44, Faded(strikeCol, a), Ui.Body);
                    }
                }
            }
        }

        /// <summary>Where a rest is drawn across the bar (see DrawSymbols).</summary>
        static float RestX(MusicSymbol s) => s.Type switch
        {
            SymbolType.Whole => NoteX(s.TimeSeconds + s.DurationSeconds / 2f) - 60f,
            SymbolType.Half => NoteX(s.TimeSeconds + s.DurationSeconds / 4f),
            _ => NoteX(s.TimeSeconds)
        };

        /// <summary>
        /// Tied semiquavers at the start of a bar shift left toward the barline 
        /// so they don't crowd the playable note immediately following them.
        /// </summary>
        static float SymbolX(MusicSymbol s)
        {
            if (s.IsRest) return RestX(s);
            float x = NoteX(s.TimeSeconds);
            
            // Only calculate the expensive barline shift if the note is actually on screen!
            if (x > -100 && x < screenWidth + 100 && s.IsTiedTail && s.Type == SymbolType.Sixteenth)
            {
                x = Math.Max(BarlineX(s.TimeSeconds) + 26f, x - 24f);
            }
            return x;
        }

        // Deferred zone draws are stored as plain structs. They used to be lambdas, which allocated a closure (plus
        // captured locals) for every chord note on screen, every frame.
        readonly record struct ZoneTail(Rectangle Rect, Color Color);
        readonly record struct ZonePill(Rectangle Rect, Color Color, float Alpha, string Text, float X, float Y);
        static readonly List<ZoneTail> zoneTails = new();
        static readonly List<ZonePill> zonePills = new();

        static void DrawZoneTails()
        {
            foreach (var t in zoneTails) Raylib.DrawRectangleRounded(t.Rect, 1f, 6, t.Color);
            zoneTails.Clear();
        }

        static void DrawZonePills()
        {
            Color ink = new(18, 18, 32, 255);
            foreach (var p in zonePills)
            {
                Raylib.DrawRectangleRounded(Grow(p.Rect, 3), 1f, 12, Faded(ink, p.Alpha));   // outline
                Raylib.DrawRectangleRounded(p.Rect, 1f, 12, Faded(p.Color, p.Alpha));
                var size = Raylib.MeasureTextEx(Ui.Body, p.Text, 26, 1);
                Raylib.DrawTextEx(Ui.Body, p.Text, new Vector2(p.X - size.X / 2, p.Y - size.Y / 2), 26, 1, Faded(ink, p.Alpha));
            }
            zonePills.Clear();
        }

        static Rectangle Grow(Rectangle r, float by) => new(r.X - by, r.Y - by, r.Width + by * 2, r.Height + by * 2);

        /// <summary>The chord block's box. DrawStaff uses the same box to leave gaps in the stave lines.</summary>
        static Rectangle ZoneRect(CompingZone z, float startX, float endX)
        {
            float staffTop = z.IsBass ? bassY : trebleY;
            // Once the start has gone past the hit line, the box is cut off there (nothing to see behind you)
            float boxLeft = Math.Max(startX - 60, hitZoneX - 60);
            return new Rectangle(boxLeft, staffTop - 30, Math.Max(endX - boxLeft - 60, 36), StepSpacing * 8 + 60);
        }

        /// <summary>Same visibility rule as DrawZones, so a gap is only cut where a block is actually drawn.</summary>
        static float ZoneAlpha(CompingZone z, float startX, float endX)
        {
            if (endX < -50 || startX > screenWidth + 50) return 0f;
            // A struck chord rides the hit line while held; once it has finished it is gone, rather than jumping
            // back to its real (already scrolled past) position left of the hit line.
            if (z.HasStruck && !z.MissedInitialStrike && levelTimer >= z.EndTime) return 0f;
            float a = Opacity(Math.Min(Math.Max(startX, hitZoneX), endX)) / 255f;
            if (z.IsBass) a *= Math.Max(0.25f, bassClefTransition);
            return a <= 0.01f ? 0f : a;
        }

        // X spans covered by chord blocks on one stave: (left, right, block alpha, mask of the stave lines a chord
        // note sits on; bit i = line i counting down from the top, block colour). Reused every frame.
        static readonly List<(float L, float R, float A, int Mask, Color Tint)> staveGaps = new();

        /// <summary>Faded strength of other stave lines inside a block, so the stave still reads.</summary>
        const float StaveUnderChordAlpha = 0.35f;

        /// <summary>
        /// Draws stave line <paramref name="line"/> with chord blocks taken into account, so the lines don't stack
        /// alpha with the blocks' translucent fill and sustain lines. Inside a block, a stave line that one of the
        /// chord's notes sits on (its sustain line runs along it) is cut out completely; the other lines are dimmed
        /// and take the block's colour (player 1 colour on the treble, player 2 on the bass). While a block is still fading in (alpha under 0.5) the change fades in with it.
        /// </summary>
        static void DrawStaveLineWithGaps(float y, int line, float x0, float x1, Color col)
        {
            float x = x0;
            foreach (var (gl, gr, ga, mask, gTint) in staveGaps)
            {
                if (gr <= x) continue;
                if (gl >= x1) break;
                if (gl > x) Raylib.DrawLineEx(new Vector2(x, y), new Vector2(gl, y), 2, col);
                float k = Math.Clamp(ga * 2f, 0f, 1f);
                float inside = (mask & (1 << line)) != 0 ? 1f - k : 1f - k * (1f - StaveUnderChordAlpha);
                float gEnd = Math.Min(gr, x1);
                if (inside > 0.01f)
                {
                    Color inCol = ColorTracker.Lerp(col, new Color(gTint.R, gTint.G, gTint.B, col.A), k);
                    Raylib.DrawLineEx(new Vector2(Math.Max(gl, x), y), new Vector2(gEnd, y), 2, Faded(inCol, (col.A / 255f) * inside));
                }
                x = Math.Max(x, gEnd);
            }
            if (x < x1) Raylib.DrawLineEx(new Vector2(x, y), new Vector2(x1, y), 2, col);
        }

        /// <summary>Which of the five stave lines (0 = top) the note sits on, or -1 for a space or ledger note.</summary>
        static int StaveLineOf(MusicSymbol note, bool bass)
        {
            float staffTop = (int)(bass ? bassY : trebleY);
            float rel = (NoteY(note) - staffTop) / (StepSpacing * 2f);
            int line = (int)MathF.Round(rel);
            return line >= 0 && line < 5 && MathF.Abs(rel - line) * StepSpacing * 2f < 1.5f ? line : -1;
        }

        /// <summary>Collects the chord-block spans for one stave, sorted and merged.</summary>
        static void CollectStaveGaps(bool bass)
        {
            staveGaps.Clear();
            foreach (var z in chart.Zones)
            {
                if (z.IsBass != bass) continue;
                float startX = NoteX(z.StartTime), endX = NoteX(z.EndTime);
                float a = ZoneAlpha(z, startX, endX);
                if (a <= 0f) continue;
                // Which stave lines carry one of the chord's notes (and so its sustain line)
                int mask = 0;
                foreach (var (note, _) in z.Tones)
                {
                    int line = StaveLineOf(note, bass);
                    if (line >= 0) mask |= 1 << line;
                }
                var r = ZoneRect(z, startX, endX);
                Color tint = z.MissedInitialStrike ? new Color(150, 150, 165, 255) : bass ? BassZoneTint : TrebleZoneTint;
                staveGaps.Add((r.X, r.X + r.Width, a, mask, tint));
            }
            if (staveGaps.Count < 2) return;
            staveGaps.Sort((p, q) => p.L.CompareTo(q.L));
            // Guard: chords shouldn't overlap. Back-to-back blocks that just touch keep their own spans (each has its
            // own lines to cut); if two ever overlap, the overlap is merged so no stretch is drawn twice.
            int w = 0;
            for (int i = 1; i < staveGaps.Count; i++)
            {
                var cur = staveGaps[w];
                var nx = staveGaps[i];
                if (nx.L < cur.R - 0.5f) staveGaps[w] = (cur.L, Math.Max(cur.R, nx.R), Math.Max(cur.A, nx.A), cur.Mask | nx.Mask, cur.Tint);
                else staveGaps[++w] = nx;
            }
            staveGaps.RemoveRange(w + 1, staveGaps.Count - w - 1);
        }

        static void DrawStaff()
        {
            Color stave = staveColor.Current;
            CollectStaveGaps(false);
            for (int i = 0; i < 5; i++)
                DrawStaveLineWithGaps((int)trebleY + i * StepSpacing * 2, i, 50, screenWidth - 50, stave);
            if (bassClefTransition > 0.01f)
            {
                CollectStaveGaps(true);
                for (int i = 0; i < 5; i++)
                    DrawStaveLineWithGaps((int)bassY + i * StepSpacing * 2, i, 50, screenWidth - 50, Faded(stave, bassClefTransition));
            }

            // Hit zone: translucent column that flashes in the judgement colour and breathes on the beat
            int hzW = 80;
            float top = trebleY - 20, bottom = bassY + StepSpacing * 8 + 20;
            Color col = ColorTracker.Lerp(new Color(255, 255, 255, (int)(70 + gameBeatPulse * 30)), Faded(hitZoneFlashColor, 0.6f), hitZoneFlash);
            Raylib.DrawRectangle(hitZoneX - hzW / 2, (int)top, hzW, (int)(bottom - top), col);
            if (hitZoneFlash > 0)
                Raylib.DrawRectangle(hitZoneX - hzW / 2 - (int)(hitZoneFlash * 14), (int)top, hzW + (int)(hitZoneFlash * 28), (int)(bottom - top), Faded(hitZoneFlashColor, hitZoneFlash * 0.25f));
            Raylib.DrawLineEx(new Vector2(hitZoneX, top), new Vector2(hitZoneX, bottom), 3, new Color(255, 255, 255, 220));

            // Subtle beat pulse for clefs (4%) and key signature accidentals (6%)
            float clefPulse = 1f + gameBeatPulse * 0.04f;
            float keyAccPulse = 1f + gameBeatPulse * 0.06f;

            Ui.TextureCentered(texTrebleClef, 50, trebleY + 4 * StepSpacing, ClefScale * clefPulse, Color.White);
            if (bassClefTransition > 0.01f)
                Ui.TextureCentered(texBassClef, 50, bassY + 3 * StepSpacing, ClefScale * clefPulse, Faded(Color.White, bassClefTransition));

            // Key signature. While a key hint is showing on an upcoming note, the sharp/flat it comes from warms to
            // gold and swells slightly, so the player can see where the unwritten accidental is coming from.
            UpdateKeySigHintGlow();
            // Key changes morph in rather than snapping: the old signature fades and slides away while the new one's
            // sharps/flats pop in one after another in gold, settling to white, and the time signature glides over.
            int keySig = chart.KeyAt(levelTimer).keySig;
            int prevSig = keySig;
            float morph = 1f;
            foreach (var kc in chart.KeyChanges)
            {
                if (kc.TimeSeconds <= 0.05f) continue;
                if (kc.TimeSeconds > levelTimer + 0.01f) break;
                float p = (levelTimer - kc.TimeSeconds) / KeySigMorphSeconds;
                if (p < 1f) { morph = Math.Max(0f, p); prevSig = chart.KeyAt(kc.TimeSeconds - 0.05f).keySig; }
                else morph = 1f;
            }
            if (morph >= 1f) prevSig = keySig;

            if (prevSig != keySig)
            {
                float outA = 1f - Ease.InOutCubic(Math.Clamp(morph / 0.55f, 0f, 1f));
                if (outA > 0.01f) DrawKeySigGlyphs(prevSig, -14f * (1f - outA), outA, 1f - 0.25f * (1f - outA), keyAccPulse, false, 0f);
            }
            int n = Math.Abs(keySig);
            DrawKeySigGlyphs(keySig, 0f, 1f, 1f, keyAccPulse, true, prevSig != keySig ? morph : 1f);

            int nPrev = Math.Abs(prevSig);
            float wNew = n > 0 ? n * 16 + 4 : 0, wOld = nPrev > 0 ? nPrev * 16 + 4 : 0;
            float tsX = 150 + Lerp(wOld, wNew, Ease.InOutCubic(prevSig != keySig ? morph : 1f));
            Ui.TextCentered(chart.TimeSigNum.ToString(), tsX + 12, trebleY - 6, 46, Color.White, Ui.Body);
            Ui.TextCentered(chart.TimeSigDen.ToString(), tsX + 12, trebleY + StepSpacing * 4 - 4, 46, Color.White, Ui.Body);

            // Barlines
            Color nc = noteColor.Current;
            for (int i = 0; i < chart.Barlines.Count; i++)
            {
                float bt = chart.Barlines[i];
                bool isFinal = i == chart.Barlines.Count - 1;

                // Fast culling: estimate the position before doing heavy layout math
                float approxX = NoteX(bt) - 60f;
                if (!isFinal && approxX > screenWidth + 200) break;
                if (!isFinal && approxX < -200) continue;

                if (!isFinal && IsKeyChangeTime(bt)) continue;   // the key change's double barline stands in for it
                float x = BarlineX(bt, isFinal);
                if (x < 50 || x > screenWidth + 20) continue;

                Color lineCol = new Color(nc.R, nc.G, nc.B, Opacity(x));

                // Standard thin barline
                Raylib.DrawLineEx(new Vector2(x, trebleY), new Vector2(x, bassY + 8 * StepSpacing), 2, lineCol);

                // Final barline: thick line 8px to the right
                if (isFinal)
                {
                    Raylib.DrawLineEx(new Vector2(x + 8, trebleY), new Vector2(x + 8, bassY + 8 * StepSpacing), 6, lineCol);
                }
            }

            // Mid-song scrolling key changes (double barline + new key accidentals + key badge). The whole block is
            // centred in the space between the last note before the change and the first note after it, and fades out
            // as it reaches the hit line, where the key signature at the start of the stave takes over.
            foreach (var kc in chart.KeyChanges)
            {
                if (kc.TimeSeconds <= 0.05f) continue;
                float approx = NoteX(kc.TimeSeconds);
                if (approx < hitZoneX - 200f || approx > screenWidth + 300f) continue;
                int cnt = Math.Abs(kc.KeySig);
                float bx = KeyChangeBarX(kc.TimeSeconds, cnt);
                if (bx < hitZoneX - 60f || bx > screenWidth + 100f) continue;
                float ka = Opacity(bx) / 255f * Math.Clamp((bx - (hitZoneX - 60f)) / 70f, 0f, 1f);
                if (ka <= 0.01f) continue;

                Color kcCol = Faded(Theme.Gold, ka);
                float botY = bassClefTransition > 0.01f ? bassY + 8 * StepSpacing : trebleY + 8 * StepSpacing;
                Raylib.DrawLineEx(new Vector2(bx - 5, trebleY), new Vector2(bx - 5, botY), 2, kcCol);
                Raylib.DrawLineEx(new Vector2(bx, trebleY), new Vector2(bx, botY), 3, kcCol);

                if (cnt == 0)
                {
                    Ui.TextureCentered(texNatural, bx + 16, trebleY + 4 * StepSpacing, AccScale * 0.78f, kcCol);
                }
                else
                {
                    for (int k = 0; k < cnt; k++)
                    {
                        int step = kc.KeySig > 0 ? StaffMath.SharpSigSteps[k] : StaffMath.FlatSigSteps[k];
                        var tex = kc.KeySig > 0 ? texSharp : texFlat;
                        float ax = bx + 14 + k * 13;
                        Ui.TextureCentered(tex, ax, trebleY + step * StepSpacing, AccScale * 0.72f, kcCol);
                        if (bassClefTransition > 0.01f)
                            Ui.TextureCentered(tex, ax, bassY + (step + 2) * StepSpacing, AccScale * 0.72f, Faded(kcCol, bassClefTransition));
                    }
                }

                Ui.Text(KeyLabel(kc.KeySig, kc.IsMinor), bx - 4, trebleY - 34, 19, kcCol, Ui.Body);
            }
        }

        const float KeySigMorphSeconds = 0.6f;

        /// <summary>
        /// Draws a key signature at the start of the stave(s). <paramref name="appear"/> &lt; 1 pops the glyphs in one
        /// after another (warm gold, settling to white); otherwise they draw normally with the key-hint glow.
        /// </summary>
        static void DrawKeySigGlyphs(int keySig, float dx, float alpha, float scaleK, float keyAccPulse, bool useGlow, float appear)
        {
            int n = Math.Abs(keySig);
            for (int i = 0; i < n; i++)
            {
                float k = 1f;
                if (appear < 1f)
                {
                    float start = 0.2f + i * (0.45f / Math.Max(1, n));
                    k = Math.Clamp((appear - start) / 0.3f, 0f, 1f);
                    if (k <= 0f) continue;
                }
                float popScale = appear < 1f ? 0.6f + 0.4f * Ease.OutBack(k) : 1f;
                float warm = appear < 1f ? 0.8f * (1f - Ease.InOutCubic(Math.Clamp((appear - 0.5f) / 0.5f, 0f, 1f))) : 0f;

                int step = keySig > 0 ? StaffMath.SharpSigSteps[i] : StaffMath.FlatSigSteps[i];
                int letter = keySig > 0 ? StaffMath.SharpOrder[i] : StaffMath.FlatOrder[i];
                var tex = keySig > 0 ? texSharp : texFlat;
                float x = 140 + i * 16 + dx;
                float gT = useGlow ? keySigHintGlow[0, letter] : 0f, gB = useGlow ? keySigHintGlow[1, letter] : 0f;
                float a = alpha * (appear < 1f ? k : 1f);
                Color cT = Faded(ColorTracker.Lerp(Color.White, Theme.Gold, Math.Max(0.6f * gT, warm)), a);
                Ui.TextureCentered(tex, x, trebleY + step * StepSpacing, AccScale * 0.8f * keyAccPulse * (1f + 0.1f * gT) * scaleK * popScale, cT);
                if (bassClefTransition > 0.01f)
                {
                    Color cB = Faded(ColorTracker.Lerp(Color.White, Theme.Gold, Math.Max(0.6f * gB, warm)), a * bassClefTransition);
                    Ui.TextureCentered(tex, x, bassY + (step + 2) * StepSpacing, AccScale * 0.8f * keyAccPulse * (1f + 0.1f * gB) * scaleK * popScale, cB);
                }
            }
        }

        static bool IsKeyChangeTime(float t)
        {
            foreach (var kc in chart.KeyChanges)
            {
                if (kc.TimeSeconds <= 0.05f) continue;
                if (kc.TimeSeconds > t + 0.03f) break;
                if (Math.Abs(kc.TimeSeconds - t) <= 0.03f) return true;
            }
            return false;
        }

        /// <summary>
        /// X of a key change's double barline: the block (barline plus its sharps/flats) is centred between the right
        /// edge of the last thing before the change and the left edge (with any accidental) of the first thing after.
        /// </summary>
        static float KeyChangeBarX(float t, int accCount)
        {
            float left = -6f, right = 14f + 13f * Math.Max(0, Math.Max(1, accCount) - 1) + 8f;   // block extent around bx
            bool Visible(MusicSymbol s) => !s.IsGhost && (bassClefTransition > 0.01f || !(s.OnBassStaff || s.HideWhenSingleStave));

            var syms = chart.Symbols;
            int idx = FirstSymbolAtOrAfter(t - 0.01f);
            float? nextLeft = null, prevRight = null;
            for (int i = idx; i < syms.Count && syms[i].TimeSeconds < t + 0.03f; i++)
            {
                var sy = syms[i];
                if (!Visible(sy)) continue;
                float lx = SymbolX(sy) - 20f - (sy.AccidentalToDraw != 0 || sy.KeyImpliedAccidental != 0 ? 42f : 0f);
                nextLeft = nextLeft.HasValue ? Math.Min(nextLeft.Value, lx) : lx;
            }
            nextLeft ??= NoteX(t) - 20f;
            for (int i = idx - 1; i >= 0 && syms[i].TimeSeconds > t - 8f; i--)
            {
                var sy = syms[i];
                if (!Visible(sy)) continue;
                if (prevRight.HasValue && sy.TimeSeconds < syms[idx - 1].TimeSeconds - 0.03f) break;
                float rx = SymbolX(sy) + 20f + (sy.IsDotted ? 12f : 0f);
                prevRight = prevRight.HasValue ? Math.Max(prevRight.Value, rx) : rx;
            }
            // No earlier note on screen nearby: sit just in front of the first note as before
            float lo = prevRight ?? nextLeft.Value - 110f;
            lo = Math.Max(lo, nextLeft.Value - 260f);
            float mid = (lo + nextLeft.Value) * 0.5f;
            return mid - (left + right) * 0.5f;
        }

        // "KEY: ..." labels are built once per key instead of once per visible key change per frame
        static readonly Dictionary<int, string> keyLabelCache = new();
        static string KeyLabel(int keySig, bool minor)
        {
            int id = keySig * 2 + (minor ? 1 : 0);
            if (!keyLabelCache.TryGetValue(id, out var label))
                keyLabelCache[id] = label = $"KEY: {StaffMath.KeyName(keySig, minor)}";
            return label;
        }

        /// <summary>
        /// Places the barline at its standard -60px offset, unless a short note/rest at the end of the 
        /// outgoing bar pushes it closer to the downbeat, in which case it centers inside the visual gap.
        /// </summary>
        // Per-frame cache: BarlineX is asked for the same barline many times a frame (staff, tied 16ths, every
        // accidental near a barline), and each answer walks the symbols around it.
        static readonly Dictionary<float, float> barlineXCache = new();
        static float barlineCacheTimer = float.NaN, barlineCacheBass = float.NaN;

        /// <summary>Index of the first symbol with TimeSeconds >= t (Symbols are sorted by time).</summary>
        static int FirstSymbolAtOrAfter(float t)
        {
            var syms = chart.Symbols;
            int lo = 0, hi = syms.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (syms[mid].TimeSeconds < t) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        static float BarlineX(float bt, bool isFinal = false)
        {
            if (barlineCacheTimer != levelTimer || barlineCacheBass != bassClefTransition)
            {
                barlineXCache.Clear();
                barlineCacheTimer = levelTimer;
                barlineCacheBass = bassClefTransition;
            }
            float key = isFinal ? -bt - 1f : bt;   // final barline gets its own slot
            if (barlineXCache.TryGetValue(key, out float cached)) return cached;
            float result = BarlineXUncached(bt, isFinal);
            barlineXCache[key] = result;
            return result;
        }

        static float BarlineXUncached(float bt, bool isFinal)
        {
            var syms = chart.Symbols;
            float beat1X = NoteX(bt);
            float defaultX = beat1X - 60f;

            // For the final barline, ensure it sits after the rightmost symbol in the final bar
            if (isFinal)
            {
                float lastBarStart = chart.Barlines.Count > 1 ? chart.Barlines[^2] : 0f;
                float endAfterLastNote = defaultX;
                for (int i = FirstSymbolAtOrAfter(lastBarStart - 0.01f); i < syms.Count; i++)
                {
                    var s = syms[i];
                    if (s.IsGhost) continue;
                    if (s.TimeSeconds > bt + 0.05f) break;
                    if (s.TimeSeconds < lastBarStart - 0.01f) continue;
                    if ((s.OnBassStaff || s.HideWhenSingleStave) && bassClefTransition < 0.01f) continue;

                    float symX = s.IsRest ? RestX(s) : NoteX(s.TimeSeconds);
                    endAfterLastNote = Math.Max(endAfterLastNote, symX + 36f);
                }
                return Math.Max(defaultX, endAfterLastNote);
            }

            // 1. Find the rightmost visual edge of any symbol at the end of the outgoing bar
            // (Used to scan from the first symbol of the song and recompute the tempo per symbol, so it got slower
            // the further into the song you were.)
            float outgoingRightEdge = float.MinValue;
            float barStartWindow = bt - chart.SecondsPerBeat(bt);
            for (int i = FirstSymbolAtOrAfter(barStartWindow); i < syms.Count; i++)
            {
                var s = syms[i];
                if (s.IsGhost) continue;
                if (s.TimeSeconds >= bt - 0.01f) break;
                if ((s.OnBassStaff || s.HideWhenSingleStave) && bassClefTransition < 0.01f) continue;

                float symX = s.IsRest ? RestX(s) : NoteX(s.TimeSeconds);
                float rightReach = 18f;
                if (s.IsDotted) rightReach = 30f;
                else if (!s.IsRest && !s.IsStemDown && s.BeamGroupID == -1 &&
                         s.Type is SymbolType.Eighth or SymbolType.Sixteenth)
                    rightReach = 28f;

                outgoingRightEdge = Math.Max(outgoingRightEdge, symX + rightReach);
            }

            float minSafeX = outgoingRightEdge + 8f;
            if (minSafeX <= defaultX) return defaultX;

            // 2. Find the leftmost visual edge of the incoming downbeat
            float incomingLeftEdge = beat1X - 20f;
            for (int i = FirstSymbolAtOrAfter(bt - 0.01f); i < syms.Count; i++)
            {
                var s = syms[i];
                if (s.IsGhost) continue;
                if (s.TimeSeconds > bt + 0.05f) break;
                if ((s.OnBassStaff || s.HideWhenSingleStave) && bassClefTransition < 0.01f) continue;

                float symX = s.IsRest ? RestX(s) : NoteX(s.TimeSeconds);
                float leftReach = (!s.IsRest && s.AccidentalToDraw != 0) ? 42f : 20f;
                incomingLeftEdge = Math.Min(incomingLeftEdge, symX - leftReach);
            }

            float maxSafeX = incomingLeftEdge - 8f;
            if (maxSafeX < minSafeX) return minSafeX;

            return (minSafeX + maxSafeX) / 2f;
        }

        /// <summary>
        /// Returns true if the note is right before a barline (at the end of a bar) 
        /// or if its accidental is squeezed tightly against a barline.
        /// </summary>
        static bool IsAccidentalNearBarline(MusicSymbol s, float noteX)
        {
            float accX = noteX - 35f;
            foreach (float bt in chart.Barlines)
            {
                if (bt < s.TimeSeconds - 0.5f) continue;
                if (bt > s.TimeSeconds + 1.0f) break; // Barlines are sorted by time

                float bx = BarlineX(bt);

                // 1. Note is at the end of the bar, right before the barline (within ~0.5 beats / 125px)
                if (bt > s.TimeSeconds + 0.01f && (bx - noteX) <= 75f)
                    return true;

                // 2. Accidental itself is physically crowded next to the barline (within 28px)
                if (Math.Abs(accX - bx) <= 28f)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Note tag: snaps to the note nearest where it was placed (same time, closest pitch on screen) and labels
        /// it with its spelled name. Placed below the notehead (or on a note too high for room above), it hangs
        /// underneath pointing up. Turns green when the note is hit and dims when it is missed.
        /// Tags are collected in DrawDecorations and drawn by DrawNoteTags after the notes, so they sit on top of stems.
        /// </summary>
        struct PendingNoteTag { public Decoration D; public float X, Y; public Color Col; public bool Additive; }
        static readonly List<PendingNoteTag> pendingNoteTags = new();

        static Rectangle DrawNoteTagDecoration(Decoration d, float x, float y, Color col)
        {
            MusicSymbol? best = null;
            float bestScore = float.MaxValue;
            var syms = chart.Symbols;
            for (int i = FirstSymbolAtOrAfter(d.SpawnTime - 4f); i < syms.Count; i++)
            {
                var s = syms[i];
                if (s.TimeSeconds > d.SpawnTime + 4f) break;
                if (s.IsRest || s.IsTiedTail || s.IsGhost) continue;
                float dx = MathF.Abs(NoteX(s.TimeSeconds) - x);
                if (dx > 70f) continue;
                float score = dx + MathF.Abs(NoteY(s) - y) * 0.6f;
                if (score < bestScore) { bestScore = score; best = s; }
            }

            float scale = Math.Max(0.05f, d.Scale);
            Vector2 notePos = best != null ? new Vector2(NoteX(best.TimeSeconds), NoteY(best)) : new Vector2(x, y);
            if (ProceduralDecorations.IsNoteMarker(d.Texture.Id))
            {
                // Plain marker: sits under the note unless it was placed clearly above it
                bool under = y >= notePos.Y - 10f;
                var st = best == null ? ProceduralDecorations.NoteTagState.Normal
                       : best.IsHit ? ProceduralDecorations.NoteTagState.Hit
                       : best.IsMissed ? ProceduralDecorations.NoteTagState.Missed
                       : ProceduralDecorations.NoteTagState.Normal;
                float hitAge = best != null ? levelTimer - best.TimeSeconds : 10f;
                ProceduralDecorations.DrawNoteMarker(notePos, scale, col, under, st, hitAge);
                return ProceduralDecorations.NoteMarkerBounds(notePos, scale, under);
            }
            bool below = y > notePos.Y + 10f || notePos.Y - ProceduralDecorations.NoteTagReach(scale) < 8f;
            int letter = 0, acc = 0;
            var state = ProceduralDecorations.NoteTagState.Unknown;
            if (best != null)
            {
                letter = best.Letter;
                acc = best.SpelledAccidental;
                state = best.IsHit ? ProceduralDecorations.NoteTagState.Hit
                      : best.IsMissed ? ProceduralDecorations.NoteTagState.Missed
                      : ProceduralDecorations.NoteTagState.Normal;
            }
            ProceduralDecorations.DrawNoteTag(notePos, scale, col, letter, acc, below, state);
            return ProceduralDecorations.NoteTagBounds(notePos, scale, below);
        }

        static void DrawNoteTags()
        {
            foreach (var p in pendingNoteTags)
            {
                if (p.Additive) Raylib.BeginBlendMode(BlendMode.Additive);
                p.D.LastBounds = DrawNoteTagDecoration(p.D, p.X, p.Y, p.Col);
                if (p.Additive) Raylib.EndBlendMode();
            }
            pendingNoteTags.Clear();
        }

        static void DrawDecorations()
        {
            pendingNoteTags.Clear();
            foreach (var d in level.Decorations)
            {
                d.WasDrawn = false;
                if (d.DespawnTime > 0 && levelTimer > d.DespawnTime) continue;
                // Static decorations wait for their spawn time; scrolling ones are visible while they travel in.
                if (d.IsStatic && levelTimer < d.SpawnTime) continue;

                if (d.IsAnimating)
                {
                    float t = Math.Clamp((levelTimer - d.AnimStartTime) / d.AnimDuration, 0f, 1f);
                    d.XOffset = Lerp(d.StartXOffset, d.TargetXOffset, t);
                    d.YOffset = Lerp(d.StartYOffset, d.TargetYOffset, t);
                    d.Scale = Lerp(d.StartScale, d.TargetScale, t);
                    d.Rotation = Lerp(d.StartRot, d.TargetRot, t);
                    Color targetCol = IsDynamicColor(d.ColorHex) ? ResolveColor(d.ColorHex, d.TargetColor) : d.TargetColor;
                    d.Tint = ColorTracker.Lerp(d.StartColor, targetCol, t);
                    if (t >= 1f) d.IsAnimating = false;
                }

                float rot = d.Rotation + d.SpinSpeed * levelTimer;
                float bob = MathF.Sin(levelTimer * d.BobSpeed) * d.BobAmplitude;
                float x = d.IsStatic ? screenWidth / 2f + d.XOffset : NoteX(d.SpawnTime) + d.XOffset;
                float y = StaffAnchorY(d.FollowStave) + d.YOffset + bob;

                float alpha = 1f;
                if (d.IsStatic && d.FadeInSec > 0)
                    alpha = Math.Clamp((levelTimer - d.SpawnTime) / d.FadeInSec, 0f, 1f);
                if (d.DespawnTime > 0 && d.FadeOutSec > 0)
                    alpha *= Math.Clamp((d.DespawnTime - levelTimer) / d.FadeOutSec, 0f, 1f);
                if (!d.IsStatic)
                {
                    if (x < -300 || x > screenWidth + 300) continue;
                    alpha *= Opacity(x) / 255f;
                }
                if (alpha <= 0.01f) continue;

                d.CustomColor?.Update(levelTimer);
                Color liveTint = (!d.IsAnimating && IsDynamicColor(d.ColorHex)) ? ResolveColor(d.ColorHex, d.Tint) : d.Tint;
                Color baseCol = d.CustomColor?.Current ?? liveTint;
                Color col = Faded(baseCol, alpha);
                bool useAdditive = d.IsAdditive || (d.CustomColor?.IsAdditive ?? false);
                if (useAdditive) Raylib.BeginBlendMode(BlendMode.Additive);

                if (d.IsText)
                {
                    var size = Ui.Measure(d.Text, d.FontSize, Ui.Body);
                    float tx = x - size.X / 2f;
                    Color baseOutline = IsDynamicColor(d.OutlineColorHex) ? ResolveColor(d.OutlineColorHex, d.OutlineColor) : d.OutlineColor;
                    var outline = Faded(baseOutline, alpha);
                    Ui.TextOutlined(d.Text, tx, y, d.FontSize, col, outline, d.OutlineThickness, Ui.Body);
                    if (d.IsBold) Ui.Text(d.Text, tx + 1.5f, y, d.FontSize, col, Ui.Body);
                    if (d.IsUnderlined) Raylib.DrawRectangle((int)tx, (int)(y + size.Y + 2), (int)size.X, 3, col);
                    d.LastBounds = new Rectangle(tx, y, size.X, size.Y);
                }
                else if (d.Texture.Id == 0)
                {
                    Raylib.DrawRectangle((int)x - 10, (int)y - 10, 20, 20, col);
                    d.LastBounds = new Rectangle(x - 10, y - 10, 20, 20);
                }
                else if (ProceduralDecorations.IsNoteTag(d.Texture.Id) || ProceduralDecorations.IsNoteMarker(d.Texture.Id))
                {
                    // Deferred so the tag draws above stems, beams and noteheads (see DrawNoteTags)
                    pendingNoteTags.Add(new PendingNoteTag { D = d, X = x, Y = y, Col = col, Additive = useAdditive });
                }
                else
                {
                    float w = d.Texture.Width * d.Scale, h = d.Texture.Height * d.Scale;
                    if (!ProceduralDecorations.TryDraw(d.Texture.Id, new Vector2(x, y), d.Scale, rot, col))
                    {
                        var dest = new Rectangle(x, y, w, h);
                        Raylib.DrawTexturePro(d.Texture, new Rectangle(0, 0, d.Texture.Width, d.Texture.Height), dest,
                                              new Vector2(dest.Width / 2, dest.Height / 2), rot, col);
                    }
                    d.LastBounds = new Rectangle(x - w / 2, y - h / 2, w, h);
                }
                if (useAdditive) Raylib.EndBlendMode();
                d.WasDrawn = true;
            }
        }

        static void DrawLevelParticles()
        {
            bool editorPreview = editor.IsOpen && editor.Paused;
            float realTime = (float)Raylib.GetTime();

            for (int eIdx = 0; eIdx < level.Events.Count; eIdx++)
            {
                var e = level.Events[eIdx].Data;
                if (e.EventType != "SpawnParticles") continue;
                if (!EventAppliesToCurrentDifficulty(e)) continue;

                float lifetime = Math.Max(0.08f, e.ParticleLifetime ?? 0.9f);
                float emitDur = Math.Max(0f, e.Duration); // 0 = instant burst, >0 = continuous stream
                float totalWindow = emitDur + lifetime;
                float elapsed = levelTimer - e.TimeSeconds;

                // While paused in the editor, loop the animation if the playhead is inside (or right on) this event
                if (editorPreview && elapsed >= -0.05f && elapsed <= totalWindow + 0.05f)
                {
                    float cycle = emitDur > 0.01f ? emitDur : lifetime + 0.2f;
                    elapsed = realTime % cycle;
                }
                else if (elapsed < 0f || elapsed > totalWindow)
                {
                    continue;
                }

                int count = Math.Clamp(e.ParticleCount ?? 28, 1, 400);
                float baseSpeed = e.ParticleSpeed ?? 240f;
                float dirDeg = e.Angle ?? -90f;          // -90 = Up by default
                float spreadDeg = e.ParticleSpread ?? 60f;
                float baseSize = Math.Max(1f, e.ParticleSize ?? 10f);
                float gravity = e.ParticleGravity ?? 0f;
                float maxOpacity = Math.Clamp(e.ParticleOpacity ?? 0.9f, 0f, 1f);
                bool isStatic = e.IsStatic ?? false;
                bool additive = e.IsAdditive ?? true;
                string shape = e.ParticleShape ?? "Circle";
                string source = e.ParticleSource ?? "Point";

                Color startCol = ResolveColor(e.ColorHex, Theme.Accent);
                Color endCol = !string.IsNullOrWhiteSpace(e.EndColorHex) ? ResolveColor(e.EndColorHex, startCol) : startCol;

                // Base origin for "Point" source
                float baseX = isStatic ? screenWidth / 2f + (e.XOffset ?? 0f) : NoteX(e.TimeSeconds) + (e.XOffset ?? 0f);
                float baseY = StaffAnchorY(e.FollowStave ?? false) + (e.YOffset ?? 0f);

                // Deterministic hash (0..1) from particle index + salt so every particle gets a stable random seed
                static float Hash01(int seed, int salt)
                {
                    uint h = (uint)(seed * 374761393 + salt * 668265263 + 1013904223);
                    h = (h ^ (h >> 13)) * 1274126177;
                    return ((h ^ (h >> 16)) & 0x7FFFFFFF) / (float)0x7FFFFFFF;
                }

                if (additive) Raylib.BeginBlendMode(BlendMode.Additive);

                for (int i = 0; i < count; i++)
                {
                    int seed = eIdx * 4099 + i;
                    float spawnOffset = emitDur > 0.01f ? (i / (float)count) * emitDur : 0f;
                    float pAge = elapsed - spawnOffset;

                    // In paused editor preview for streams, wrap particle age so the stream looks continuous
                    if (editorPreview && emitDur > 0.01f)
                        pAge = ((realTime - spawnOffset) % lifetime + lifetime) % lifetime;

                    if (pAge < 0f || pAge > lifetime) continue;
                    float t = pAge / lifetime; // 0 -> 1 normalized life

                    // 1. Source Spawn Position
                    float rPosX = Hash01(seed, 1), rPosY = Hash01(seed, 2);
                    Vector2 spawnPos = source switch
                    {
                        "HitLine"    => new(hitZoneX + (rPosX - 0.5f) * 24f + (e.XOffset ?? 0f),
                                            Lerp(trebleY - 30f, bassY + 8 * StepSpacing + 30f, rPosY) + (e.YOffset ?? 0f)),
                        "BottomEdge" => new(rPosX * screenWidth, screenHeight + 10f + (e.YOffset ?? 0f)),
                        "TopEdge"    => new(rPosX * screenWidth, -10f + (e.YOffset ?? 0f)),
                        "LeftEdge"   => new(-10f + (e.XOffset ?? 0f), rPosY * screenHeight),
                        "RightEdge"  => new(screenWidth + 10f + (e.XOffset ?? 0f), rPosY * screenHeight),
                        "FullScreen" => new(rPosX * screenWidth, rPosY * screenHeight),
                        "Character"  => new(hitZoneX + (e.XOffset ?? 0f), floorY - 55f + (e.YOffset ?? 0f)),
                        _            => new(baseX, baseY) // "Point"
                    };

                    // 2. Velocity & Gravity Trajectory
                    float angleJitter = (Hash01(seed, 3) - 0.5f) * spreadDeg;
                    float rad = (dirDeg + angleJitter) * (MathF.PI / 180f);
                    float speed = baseSpeed * (0.45f + 0.75f * Hash01(seed, 4));
                    Vector2 vel = new(MathF.Cos(rad) * speed, MathF.Sin(rad) * speed);

                    Vector2 pos = new(
                        spawnPos.X + vel.X * pAge,
                        spawnPos.Y + vel.Y * pAge + 0.5f * gravity * pAge * pAge
                    );

                    // Instantaneous velocity vector (for orienting Sparks)
                    Vector2 instVel = new(vel.X, vel.Y + gravity * pAge);

                    // 3. Colour, Opacity & Scale over lifetime
                    Color col = ColorTracker.Lerp(startCol, endCol, t);
                    float fadeIn = Math.Clamp(t / 0.1f, 0f, 1f);
                    float fadeOut = 1f - MathF.Pow(t, 1.6f);
                    float alpha = maxOpacity * fadeIn * fadeOut;
                    if (!isStatic && source == "Point") alpha *= Opacity(pos.X) / 255f;
                    if (alpha <= 0.01f) continue;

                    float sizeVar = 0.65f + 0.6f * Hash01(seed, 5);
                    float size = baseSize * sizeVar * (shape == "Ring" ? (0.4f + t * 1.4f) : (1f - t * 0.35f));
                    float rot = (Hash01(seed, 6) * 360f) + (Hash01(seed, 7) - 0.5f) * 360f * pAge;

                    DrawParticleShape(shape, pos, instVel, size, rot, Faded(col, alpha));
                }

                if (additive) Raylib.EndBlendMode();
            }
        }

        /// <summary>Bright centre of a particle: its own colour lifted a little toward white (was pure white).</summary>
        static Color ParticleCore(Color col) => ColorTracker.Lerp(new Color(col.R, col.G, col.B, (byte)255), Color.White, 0.22f);

        public static void DrawParticleShape(string shape, Vector2 pos, Vector2 vel, float size, float rot, Color col)
        {
            switch (shape)
            {
                case "Spark":
                    float speed = vel.Length();
                    Vector2 dir = speed > 0.01f ? vel / speed : new Vector2(1, 0);
                    float tailLen = Math.Max(size * 2.2f, Math.Min(size * 5f, speed * 0.045f));
                    Vector2 tail = pos - dir * tailLen;
                    Raylib.DrawLineEx(tail, pos, Math.Max(1.5f, size * 0.42f), col);
                    Raylib.DrawCircleV(pos, Math.Max(1.5f, size * 0.35f), Faded(ParticleCore(col), col.A / 255f * 0.85f));
                    break;

                case "Star":
                    // 4-point glint star (two perpendicular elongated diamonds + bright center)
                    for (int k = 0; k < 2; k++)
                    {
                        float a = (rot * 0.3f + k * 90f) * (MathF.PI / 180f);
                        Vector2 d = new(MathF.Cos(a), MathF.Sin(a));
                        Vector2 p = new(-d.Y, d.X);
                        float len = size * 1.6f, thick = Math.Max(1.5f, size * 0.32f);
                        Raylib.DrawLineEx(pos - d * len, pos + d * len, thick, col);
                        Raylib.DrawLineEx(pos - p * (len * 0.35f), pos + p * (len * 0.35f), thick * 1.4f, col);
                    }
                    Raylib.DrawCircleV(pos, Math.Max(1.5f, size * 0.35f), Faded(ParticleCore(col), col.A / 255f * 0.9f));
                    break;

                case "Diamond":
                    Raylib.DrawPoly(pos, 4, size * 1.2f, 45f, col);
                    Raylib.DrawPoly(pos, 4, size * 0.55f, 45f, Faded(ParticleCore(col), col.A / 255f * 0.65f));
                    break;

                case "Triangle":
                    Raylib.DrawPoly(pos, 3, size * 1.25f, rot, col);
                    break;

                case "Square":
                    var sq = new Rectangle(pos.X, pos.Y, size * 1.5f, size * 1.5f);
                    Raylib.DrawRectanglePro(sq, new Vector2(sq.Width / 2f, sq.Height / 2f), rot, col);
                    break;

                case "Ring":
                    Raylib.DrawRing(pos, Math.Max(1f, size - 2.5f), size + 1f, 0, 360, 24, col);
                    break;

                case "Note":
                    if (texHeadCrotchet.Id != 0)
                    {
                        float s = (size * 2.2f) / Math.Max(1, texHeadCrotchet.Width);
                        Ui.TextureCentered(texHeadCrotchet, pos.X, pos.Y, s, col);
                    }
                    else Raylib.DrawCircleV(pos, size, col);
                    break;

                case "Hexagon":
                    Raylib.DrawPoly(pos, 6, size * 1.2f, rot, col);
                    Raylib.DrawPolyLines(pos, 6, size * 1.2f, rot, Faded(ParticleCore(col), col.A / 255f * 0.5f));
                    break;

                case "Plus":
                    float arm = size * 1.25f;
                    float thickPlus = Math.Max(2f, size * 0.45f);
                    Raylib.DrawLineEx(pos - new Vector2(arm, 0), pos + new Vector2(arm, 0), thickPlus, col);
                    Raylib.DrawLineEx(pos - new Vector2(0, arm), pos + new Vector2(0, arm), thickPlus, col);
                    break;

                case "Cross":
                    float cArm = size * 1.25f;
                    float cThick = Math.Max(2f, size * 0.4f);
                    float r1 = rot * (MathF.PI / 180f), r2 = (rot + 90f) * (MathF.PI / 180f);
                    Vector2 d1 = new(MathF.Cos(r1) * cArm, MathF.Sin(r1) * cArm);
                    Vector2 d2 = new(MathF.Cos(r2) * cArm, MathF.Sin(r2) * cArm);
                    Raylib.DrawLineEx(pos - d1, pos + d1, cThick, col);
                    Raylib.DrawLineEx(pos - d2, pos + d2, cThick, col);
                    break;

                default: // "Circle"
                    Raylib.DrawCircleV(pos, size * 1.35f, Faded(col, 0.35f));
                    Raylib.DrawCircleV(pos, size * 0.85f, col);
                    Raylib.DrawCircleV(pos, size * 0.4f, Faded(ParticleCore(col), col.A / 255f * 0.75f));
                    break;
            }
        }

        static void DrawGradients(string layer)
        {
            const int pad = 40; // Overscan prevents seams at screen edges during Fx.Shake
            int w = screenWidth, h = screenHeight;

            foreach (var ge in level.Events)
            {
                var e = ge.Data;
                if (e.EventType != "SpawnGradient") continue;
                if (!string.Equals(e.GradientLayer ?? "Behind Stave", layer, StringComparison.OrdinalIgnoreCase)) continue;
                if (!EventAppliesToCurrentDifficulty(e)) continue;

                // Compute 0..1 envelope (supports Span via LeaveBar, Pulse via Fade/Hold, or permanent Stay)
                float env;
                if (e.DespawnSec > 0f)
                {
                    if (levelTimer < e.TimeSeconds || levelTimer > e.DespawnSec) continue;
                    float fadeIn = e.FadeInSec > 0.001f ? Math.Clamp((levelTimer - e.TimeSeconds) / e.FadeInSec, 0f, 1f) : 1f;
                    float fadeOut = e.FadeOutSec > 0.001f ? Math.Clamp((e.DespawnSec - levelTimer) / e.FadeOutSec, 0f, 1f) : 1f;
                    env = Math.Min(fadeIn, fadeOut);
                }
                else if (e.FadeInSec > 0f || e.HoldSec > 0f || e.FadeOutSec > 0f)
                {
                    float elapsed = levelTimer - e.TimeSeconds;
                    float total = e.FadeInSec + e.HoldSec + e.FadeOutSec;
                    if (elapsed < 0f || elapsed > total) continue;
                    if (elapsed < e.FadeInSec) env = elapsed / Math.Max(0.001f, e.FadeInSec);
                    else if (elapsed < e.FadeInSec + e.HoldSec) env = 1f;
                    else env = 1f - (elapsed - e.FadeInSec - e.HoldSec) / Math.Max(0.001f, e.FadeOutSec);
                }
                else
                {
                    if (levelTimer < e.TimeSeconds) continue;
                    env = 1f;
                }

                if (env <= 0.005f) continue;

                float pulseAmt = Math.Clamp(e.GradientBeatPulse ?? 0f, 0f, 1f);
                float opacity = Math.Clamp((e.GradientOpacity ?? 0.65f) * env * (1f + pulseAmt * gameBeatPulse * 0.55f), 0f, 1f);
                float size = Math.Clamp((e.GradientSize ?? 0.45f) * (1f + pulseAmt * gameBeatPulse * 0.12f), 0.05f, 1.2f);
                if (opacity <= 0.005f) continue;

                Color c1 = ResolveColor(e.ColorHex, new Color(255, 140, 0, 255));
                bool hasEnd = !string.IsNullOrWhiteSpace(e.EndColorHex);
                Color c2 = hasEnd ? ResolveColor(e.EndColorHex, c1) : new Color((int)c1.R, c1.G, c1.B, 0);

                // Transparent endpoint keeps c1's RGB so bright colours (like orange) never fade through muddy grey
                Color colA = Faded(c1, opacity);
                Color colB = hasEnd ? Faded(c2, opacity) : new Color((int)c1.R, c1.G, c1.B, 0);

                bool additive = e.IsAdditive ?? false;
                if (additive) Raylib.BeginBlendMode(BlendMode.Additive);

                switch (e.GradientStyle ?? "Bottom")
                {
                    case "Bottom":
                        {
                            int gh = (int)(h * size);
                            Raylib.DrawRectangleGradientV(-pad, h - gh, w + pad * 2, gh + pad, colB, colA);
                            break;
                        }
                    case "Top":
                        {
                            int gh = (int)(h * size);
                            Raylib.DrawRectangleGradientV(-pad, -pad, w + pad * 2, gh + pad, colA, colB);
                            break;
                        }
                    case "Left":
                        {
                            int gw = (int)(w * size);
                            Raylib.DrawRectangleGradientH(-pad, -pad, gw + pad, h + pad * 2, colA, colB);
                            break;
                        }
                    case "Right":
                        {
                            int gw = (int)(w * size);
                            Raylib.DrawRectangleGradientH(w - gw, -pad, gw + pad, h + pad * 2, colB, colA);
                            break;
                        }
                    case "Floor Glow":
                        {
                            // Peaks right along floorY, glowing upward above the floor and filling softly down behind it
                            int fy = (int)floorY;
                            int upH = (int)(h * size);
                            Raylib.DrawRectangleGradientV(-pad, fy - upH, w + pad * 2, upH, colB, colA);
                            Raylib.DrawRectangleGradientV(-pad, fy, w + pad * 2, h - fy + pad, colA, hasEnd ? colB : Faded(c1, opacity * 0.7f));
                            break;
                        }
                    case "Top & Bottom":
                        {
                            int gh = (int)(h * size * 0.5f);
                            Raylib.DrawRectangleGradientV(-pad, -pad, w + pad * 2, gh + pad, colA, colB);
                            Raylib.DrawRectangleGradientV(-pad, h - gh, w + pad * 2, gh + pad, colB, colA);
                            break;
                        }
                    case "Edges":
                        {
                            int gh = (int)(h * size * 0.45f);
                            int gw = (int)(w * size * 0.45f);
                            Raylib.DrawRectangleGradientV(-pad, -pad, w + pad * 2, gh + pad, colA, colB);
                            Raylib.DrawRectangleGradientV(-pad, h - gh, w + pad * 2, gh + pad, colB, colA);
                            Raylib.DrawRectangleGradientH(-pad, -pad, gw + pad, h + pad * 2, colA, colB);
                            Raylib.DrawRectangleGradientH(w - gw, -pad, gw + pad, h + pad * 2, colB, colA);
                            break;
                        }
                    case "Full Vertical":
                        Raylib.DrawRectangleGradientV(-pad, -pad, w + pad * 2, h + pad * 2, colA, hasEnd ? colB : Faded(c1, opacity * 0.1f));
                        break;
                    case "Full Horizontal":
                        Raylib.DrawRectangleGradientH(-pad, -pad, w + pad * 2, h + pad * 2, colA, hasEnd ? colB : Faded(c1, opacity * 0.1f));
                        break;
                }

                if (additive) Raylib.EndBlendMode();
            }
        }

        static void DrawBeams()
        {
            foreach (var g in chart.Beams)
            {
                var first = g.Notes[0];
                var last = g.Notes[^1];
                bool allBeamNotesHit = true;
                for (int i = 0; i < g.Notes.Count; i++)
                    if (!g.Notes[i].IsHit) { allBeamNotesHit = false; break; }
                if (allBeamNotesHit) continue;
                
                int stemDX = g.StemDown ? -18 : 15;
                float firstX = NoteX(first.TimeSeconds) + stemDX, lastX = NoteX(last.TimeSeconds) + stemDX;
                if (lastX < 50 || firstX > screenWidth + 50) continue;

                int stemDY = g.StemDown ? 110 : -110;
                float firstBeamY = NoteY(first) + stemDY, lastBeamY = NoteY(last) + stemDY;

                // Extend beams of very low/high notes to reach the middle line
                float midY = (first.OnBassStaff && bassClefTransition > 0.5f ? bassY : trebleY) + 4 * StepSpacing;
                if (!g.StemDown) { firstBeamY = Math.Min(firstBeamY, midY); lastBeamY = Math.Min(lastBeamY, midY); }
                else { firstBeamY = Math.Max(firstBeamY, midY); lastBeamY = Math.Max(lastBeamY, midY); }

                float span = lastX - firstX;
                float BeamY(float x) => span == 0 ? firstBeamY : firstBeamY + (x - firstX) / span * (lastBeamY - firstBeamY);
                int secondary = g.StemDown ? -10 : 10;
                bool IsSemi(int i) => g.Notes[i].Type == SymbolType.Sixteenth;

                for (int i = 0; i < g.Notes.Count - 1; i++)
                {
                    float sx = NoteX(g.Notes[i].TimeSeconds) + stemDX, ex = NoteX(g.Notes[i + 1].TimeSeconds) + stemDX;
                    Color c1 = g.Notes[i].CustomColor?.Current ?? noteColor.Current;
                    Color c2 = g.Notes[i + 1].CustomColor?.Current ?? noteColor.Current;
                    Color c = ColorTracker.Lerp(c1, c2, 0.5f);
                    float a = (Opacity(sx) + Opacity(ex)) / 2f / 255f;
                    Raylib.DrawLineEx(new Vector2(sx, BeamY(sx)), new Vector2(ex, BeamY(ex)), 6, Faded(c, a));
                    // Second beam only between two semiquavers, so a quaver + semiquaver gets one full beam
                    // and a short stub for the semiquaver.
                    if (IsSemi(i) && IsSemi(i + 1))
                        Raylib.DrawLineEx(new Vector2(sx, BeamY(sx) + secondary), new Vector2(ex, BeamY(ex) + secondary), 6, Faded(c, a));
                }

                // Stubs ("beamlets") for semiquavers with no semiquaver beside them. Standard engraving: the stub
                // points into the group, i.e. right on the first note, left on the last (e.g. dotted quaver + semiquaver),
                // and left in the middle of a group.
                for (int i = 0; i < g.Notes.Count; i++)
                {
                    if (!IsSemi(i)) continue;
                    bool leftSemi = i > 0 && IsSemi(i - 1), rightSemi = i < g.Notes.Count - 1 && IsSemi(i + 1);
                    if (leftSemi || rightSemi) continue;
                    float sx = NoteX(g.Notes[i].TimeSeconds) + stemDX;
                    float neighbourX = i == 0 ? NoteX(g.Notes[1].TimeSeconds) + stemDX : NoteX(g.Notes[i - 1].TimeSeconds) + stemDX;
                    float stub = Math.Min(28f, Math.Abs(neighbourX - sx) * 0.45f) * (i == 0 ? 1 : -1);
                    Color c = g.Notes[i].CustomColor?.Current ?? noteColor.Current;
                    float ex = sx + stub;
                    Raylib.DrawLineEx(new Vector2(sx, BeamY(sx) + secondary), new Vector2(ex, BeamY(ex) + secondary), 6, Faded(c, Opacity(sx) / 255f));
                }

                for (int i = 0; i < g.Notes.Count; i++)
                {
                    float x = NoteX(g.Notes[i].TimeSeconds);
                    float sx = x + stemDX;
                    float fromY = NoteY(g.FarNotes[i]);
                    Color baseCol = g.Notes[i].CustomColor?.Current ?? noteColor.Current;
                    // Dim the stem if this specific note in the beam has already been hit
                    Color c = g.Notes[i].IsHit ? new Color(130, 130, 140, 120) : baseCol;
                    Raylib.DrawLineEx(new Vector2(sx, fromY), new Vector2(sx, BeamY(sx)), 4, Faded(c, Opacity(x) / 255f));
                }
            }
        }

        /// <summary>
        /// The "3" on triplets. A group that is exactly one beam gets the number just outside the beam; anything
        /// else (crotchet triplets, groups with rests or flags) gets a bracket with the number in the middle.
        /// </summary>
        static void DrawTuplets()
        {
            foreach (var g in chart.Tuplets)
            {
                var m = g.Members;
                float firstX = NoteX(m[0].TimeSeconds), lastX = NoteX(m[^1].TimeSeconds);
                if (lastX < -50 || firstX > screenWidth + 50) continue;
                // Allocation-free replacement for m.Where(n => !n.IsRest).ToList() (runs every frame)
                var notes = tupletNotesScratch;
                notes.Clear();
                bool allHit = true;
                foreach (var n in m)
                {
                    if (!n.IsRest) notes.Add(n);
                    if (!n.IsHit) allHit = false;
                }
                if (notes.Count > 0 && allHit) continue;
                if (notes.Count == 0 && firstX < hitZoneX) continue;
                // Bass notes are drawn even on a single stave, bass rests only once the bass clef is showing
                float fade = g.OnBass && notes.Count == 0 ? bassClefTransition : 1f;
                if (fade < 0.01f) continue;
                float a = Opacity((firstX + lastX) / 2f) / 255f * fade;
                if (a <= 0) continue;
                var colorFrom = m[0];
                foreach (var n in notes)
                    if (!n.IsHit) { colorFrom = n; break; }
                Color col = Faded(colorFrom.CustomColor?.Current ?? noteColor.Current, a);
                const float size = 60f;

                // Exactly one beam, no rests: number over (or under) the middle of the beam
                int beamId = notes.Count == m.Count && notes.Count > 1 ? notes[0].BeamGroupID : -1;
                BeamGroup? beam = null;
                if (beamId != -1)
                {
                    bool singleBeam = true;
                    foreach (var n in notes)
                        if (n.BeamGroupID != beamId) { singleBeam = false; break; }
                    if (singleBeam)
                    {
                        // Count distinct chord ids without LINQ (Distinct() allocates a HashSet per frame)
                        int distinctChords = 0;
                        for (int i = 0; i < notes.Count; i++)
                        {
                            bool seen = false;
                            for (int k = 0; k < i; k++)
                                if (notes[k].ChordID == notes[i].ChordID) { seen = true; break; }
                            if (!seen) distinctChords++;
                        }
                        foreach (var b in chart.Beams)
                            if (b.Notes.Count > 0 && b.Notes[0].BeamGroupID == beamId && b.Notes.Count == distinctChords) { beam = b; break; }
                    }
                }
                if (beam != null)
                {
                    int stemDX = beam.StemDown ? -18 : 15, stemDY = beam.StemDown ? 110 : -110;
                    float x1 = NoteX(beam.Notes[0].TimeSeconds) + stemDX, x2 = NoteX(beam.Notes[^1].TimeSeconds) + stemDX;
                    float y1 = NoteY(beam.Notes[0]) + stemDY, y2 = NoteY(beam.Notes[^1]) + stemDY;
                    float midY = (y1 + y2) / 2f;
                    float ty = beam.StemDown ? midY + 10 : midY - 10 - size;
                    Ui.TextCentered("3", (x1 + x2) / 2f, ty, size, col, Ui.Body);
                    continue;
                }

                // Bracket on the stem side, clear of the stems (including lengthened low-note stems) and rests
                int stemsUp = 0;
                foreach (var n in notes) if (!n.IsStemDown) stemsUp++;   // plain loop: LINQ Count() boxes a List enumerator
                bool up = notes.Count == 0 || stemsUp * 2 >= notes.Count;
                float edge = up ? float.MaxValue : float.MinValue;
                float midLineY = (g.OnBass && bassClefTransition > 0.5f ? bassY : trebleY) + 4 * StepSpacing;

                foreach (var n in m)
                {
                    float y;
                    if (n.IsRest)
                    {
                        y = (n.OnBassStaff ? bassY : trebleY) + 4 * StepSpacing + (up ? -40 : 40);
                    }
                    else
                    {
                        float ny = NoteY(n);
                        float tipY = n.Type == SymbolType.Whole ? ny : ny + (n.IsStemDown ? 110 : -110);
                        if (!n.IsStemDown && tipY > midLineY) tipY = midLineY;
                        else if (n.IsStemDown && tipY < midLineY) tipY = midLineY;

                        y = up ? Math.Min(ny - 30, tipY) : Math.Max(ny + 30, tipY);
                    }
                    edge = up ? Math.Min(edge, y) : Math.Max(edge, y);
                }

                float lineY = up ? edge - 30 : edge + 30;
                // Ends just after the last note (or before the next beat), so neighbouring brackets never touch
                float bx1 = firstX - 22;
                float bx2 = Math.Max(lastX, NoteX(m[^1].TimeSeconds) + 10); //!!!
                float cx = (bx1 + bx2) / 2f, gap = 30f, hook = up ? 12f : -12f;
                Raylib.DrawLineEx(new Vector2(bx1, lineY + hook), new Vector2(bx1, lineY), 3, col);
                Raylib.DrawLineEx(new Vector2(bx1, lineY), new Vector2(cx - gap, lineY), 3, col);
                Raylib.DrawLineEx(new Vector2(cx + gap, lineY), new Vector2(bx2, lineY), 3, col);
                Raylib.DrawLineEx(new Vector2(bx2, lineY), new Vector2(bx2, lineY + hook), 3, col);
                Ui.TextCentered("3", cx, lineY - size / 2f - 2, size, col, Ui.Body);
            }
        }

        static void DrawCombatLane()
        {
            Color stave = staveColor.Current;
            Color floorCol = floorColor.Current;
            if (floorColor.IsAdditive) Raylib.BeginBlendMode(BlendMode.Additive);

            // Floor sprite behind the default floor line and scrolling ticks
            if (currentFloor.Id != 0)
            {
                float targetH = screenHeight - floorY;
                float fScale = targetH / currentFloor.Height;
                float fw = currentFloor.Width * fScale;
                float floorScrollSpeed = (float)chart.BeatPosition(levelTimer) * PixelsPerBeat * 1.4f;
                float fScroll = (floorScrollSpeed % fw + fw) % fw;
                for (float x = -fScroll; x < screenWidth; x += fw)
                    Raylib.DrawTextureEx(currentFloor, new Vector2(x, floorY), 0f, fScale, floorCol);
            }

            Raylib.DrawRectangleGradientV(0, (int)floorY, screenWidth, 14, Faded(floorCol, 0.25f), new Color(0, 0, 0, 0));
            Raylib.DrawLineEx(new Vector2(0, floorY), new Vector2(screenWidth, floorY), 2, Faded(floorCol, 0.5f));

            // Scrolling ground ticks so the lane feels like it's moving
            float spacing = 90f;
            float off = (((float)chart.BeatPosition(levelTimer) * PixelsPerBeat * EnemySpeedMultiplier) % spacing + spacing) % spacing;
            for (float x = -off; x < screenWidth; x += spacing)
                Raylib.DrawLineEx(new Vector2(x, floorY + 6), new Vector2(x - 18, floorY + 18), 2, Faded(floorCol, 0.18f));

            if (floorColor.IsAdditive) Raylib.EndBlendMode();

            // Player: animated sprite sheet that breathes, lunges, and flinches.
            float squash = gameBeatPulse * 0.08f;
            float lunge = attackTimer > 0 ? MathF.Sin(attackTimer / 0.18f * MathF.PI) * 26f : 0f;
            float knock = hurtTimer > 0 ? -MathF.Sin(hurtTimer / 0.35f * MathF.PI) * 18f : 0f;
            float px = hitZoneX + lunge + knock;
            Color bodyTint = hurtTimer > 0 && (int)(hurtTimer * 30) % 2 == 0 ? Theme.Miss : Color.White;

            // Player character grid-based animation
            Texture2D trebleTex = GetTexture(activeTrebleChar);
            if (trebleTex.Id == 0) trebleTex = GetTexture("TehiloKai");
            if (trebleTex.Id != 0)
            {
                // Define the fixed-grid bounds
                float frameW = 654f;
                float frameH = 675f;
                
                // Track states (Row 0 = Running, Row 1 = Attacking)
                int currentState = 0; 
                int currentFrame = 0;

                if (attackTimer > 0)
                {
                    currentState = 1; // Row 1: Sword attack
                    
                    // The attack sequence lasts 0.18 seconds in total.
                    // Split 0.18 seconds across 6 unique attack frames (0.18 / 6 = 0.03s per frame).
                    float attackProgress = Math.Clamp(1.0f - (attackTimer / 0.18f), 0f, 1f);
                    currentFrame = (int)(attackProgress * 6);
                    if (currentFrame > 5) currentFrame = 5; // clamp to prevent overflows
                }
                else
                {
                    currentState = 0; // Row 0: Running
                    
                    // Loop the 10 running frames at 12 frames per second
                    currentFrame = (((int)(levelTimer * 20f) % 10) + 10) % 10;
                }

                // Slice out the exact grid cell on the sprite sheet (X=column, Y=row)
                Rectangle sourceRec = new Rectangle(currentFrame * frameW, currentState * frameH, frameW, frameH);

                // Make sure Tehilo's proportions look right based on the wider aspect of this sheet.
                // We'll calculate a scale using height so the bottom alignments match exactly.
                float scale = 130f / frameH;
                float destW = frameW * scale;
                float destH = frameH * scale;

                // A slight visual "ghosting/echo" effect for high-speed motion when lunging
                if (attackTimer > 0)
                {
                    Rectangle ghostDest = new Rectangle(px - destW / 2 - lunge * 0.6f, floorY - destH, destW, destH);
                    Raylib.DrawTexturePro(trebleTex, sourceRec, ghostDest, Vector2.Zero, 0f, Faded(bodyTint, 0.35f));
                }

                // Main character render at the correct position
                Rectangle destRec = new Rectangle(px - destW / 2, floorY - destH, destW, destH);
                DrawOutlinedCharacter(trebleTex, sourceRec, destRec, scale, bodyTint, Char1Color);
            }
            else
            {
                // FALLBACK: Back to blue box if image hasn't loaded
                float w = 30 * (1 + squash), h = 50 * (1 - squash);
                if (attackTimer > 0) Raylib.DrawRectangleRec(new Rectangle(px - w / 2 - lunge * 0.6f, floorY - h, w, h), Faded(Color.SkyBlue, 0.3f));
                Color boxColor = bodyTint == Color.White ? Color.SkyBlue : bodyTint;
                Raylib.DrawRectangleRec(new Rectangle(px - w / 2, floorY - h, w, h), boxColor);
                Raylib.DrawRectangleLinesEx(new Rectangle(px - w / 2, floorY - h, w, h), 2, new Color(255, 255, 255, 120));
            }

            // Pink character: the bass stave's fighter (Elyra). 
            // Drops in with the bass clef using bassClefTransition.
            if (bassClefTransition > 0.01f)
            {
                float pLunge = pinkAttackTimer > 0 ? MathF.Sin(pinkAttackTimer / 0.18f * MathF.PI) * 26f : 0f;
                float pKnock = pinkHurtTimer > 0 ? -MathF.Sin(pinkHurtTimer / 0.35f * MathF.PI) * 18f : 0f;
                float pSquash = gameBeatPulse * 0.08f;
                float ppx = PinkX + 15 + pLunge + pKnock;
                
                // This makes her drop down from slightly above the floor when the stave appears
                float drop = (1f - bassClefTransition) * 20;
                
                // Flash red when hurt, otherwise default to white so the sprite's natural colors show
                Color pBodyTint = pinkHurtTimer > 0 && (int)(pinkHurtTimer * 30) % 2 == 0 ? Theme.Miss : Color.White;
                // Fade her opacity based on the bass clef
                Color elyraTint = Faded(pBodyTint, bassClefTransition);

                Texture2D bassTex = GetTexture(activeBassChar);
                if (bassTex.Id == 0) bassTex = GetTexture("Elyra");

                if (bassTex.Id != 0)
                {
                    float frameW = 654f;
                    float frameH = 675f;
                    int currentState = 0;
                    int currentFrame = 0;

                    if (pinkAttackTimer > 0)
                    {
                        currentState = 1; // Row 1: Magic Staff Attack
                        float attackProgress = Math.Clamp(1.0f - (pinkAttackTimer / 0.18f), 0f, 1f);
                        currentFrame = (int)(attackProgress * 6);
                        if (currentFrame > 5) currentFrame = 5;
                    }
                    else
                    {
                        currentState = 0; // Row 0: Running
                        currentFrame = (((int)(levelTimer * 20f) % 10) + 10) % 10;
                    }

                    Rectangle sourceRec = new Rectangle(currentFrame * frameW, currentState * frameH, frameW, frameH);

                    float scale = 130f / frameH;
                    float destW = frameW * scale;
                    float destH = frameH * scale;

                    // Faint ghosting trail when attacking
                    if (pinkAttackTimer > 0)
                    {
                        Rectangle ghostDest = new Rectangle(ppx - destW / 2 - pLunge * 0.6f, floorY - destH - drop, destW, destH);
                        Raylib.DrawTexturePro(bassTex, sourceRec, ghostDest, Vector2.Zero, 0f, Faded(elyraTint, 0.35f));
                    }

                    Rectangle destRec = new Rectangle(ppx - destW / 2, floorY - destH - drop, destW, destH);
                    DrawOutlinedCharacter(bassTex, sourceRec, destRec, scale, elyraTint, Char2Color);
                }
                else
                {
                    // FALLBACK: Back to pink box if image hasn't loaded
                    float pw = 30 * (1 + pSquash), ph = 50 * (1 - pSquash);
                    Color pink = new(255, 100, 200, 255);
                    Color fallbackBody = pinkHurtTimer > 0 && (int)(pinkHurtTimer * 30) % 2 == 0 ? Theme.Miss : pink;
                    
                    if (pinkAttackTimer > 0) Raylib.DrawRectangleRec(new Rectangle(ppx - pw / 2 - pLunge * 0.6f, floorY - ph - drop, pw, ph), Faded(pink, 0.3f * bassClefTransition));
                    var pr = new Rectangle(ppx - pw / 2, floorY - ph - drop, pw, ph);
                    Raylib.DrawRectangleRec(pr, Faded(fallbackBody, bassClefTransition));
                    Raylib.DrawRectangleLinesEx(pr, 2, new Color(255, 255, 255, (int)(120 * bassClefTransition)));
                }
            }

            // Enemies for every playable note (ghost notes don't spawn enemies any more)
            foreach (var s in chart.Symbols)
            {
                if (!s.IsPlayable || s.EnemyResolved) continue;
                bool useBass = BassHand(s.OnBassStaff);
                float rawEx = EnemyX(s.TimeSeconds, s.OnBassStaff);

                if (rawEx > screenWidth + 60) break;
                if (rawEx < -200) continue;

                float ex = VisibleEnemyX(rawEx, useBass);
                float until = s.TimeSeconds - levelTimer;
                float windup = Math.Clamp(1f - until / 0.32f, 0f, 1f);
                windup *= windup;

                var (fam, acc) = GetEnemyVisual(s);
                float bob = fam == EnemyFamily.C ? 0f : MathF.Sin((float)Raylib.GetTime() * 8 + s.TimeSeconds * 5) * 3 * (1f - windup * 0.65f);
                float ey = EnemyY(s) + bob;
                Color baseTint = s.IsMissed ? new Color(255, 160, 160, 255) : useBass ? new Color(255, 190, 235, 255) : Color.White;
                Color tint = Faded(baseTint, EnemyOpacity(ex) / 255f);

                DrawProceduralEnemy(ex, ey, 1f, tint, fam, acc, s.TimeSeconds * 5f, windup);
            }

            // One big enemy per chord zone
            foreach (var z in chart.Zones)
            {
                if (z.EnemyResolved) continue;
                bool useBass = BassHand(z.IsBass);
                float rawEx = ZoneEnemyX(z);

                if (rawEx < -200 || rawEx > screenWidth + 80) continue;
                float ex = z.MissedInitialStrike ? rawEx : VisibleEnemyX(rawEx, useBass);
                float until = z.StartTime - levelTimer;
                float windup = z.MissedInitialStrike ? 0f : Math.Clamp(1f - until / 0.35f, 0f, 1f);
                windup *= windup;

                Color zoneTint = z.IsBass ? new Color(255, 170, 225, 255) : new Color(190, 220, 255, 255);
                DrawProceduralEnemy(ex, floorY, 1.6f, Faded(zoneTint, EnemyOpacity(ex) / 255f), EnemyFamily.Default, 0, z.StartTime * 3f, windup);
            }

            // Missed-enemy lunge attacks: whip into the fighter, flash on impact, then recoil & fade
            foreach (var l in enemyLunges)
            {
                float p = Math.Clamp(1f - l.Timer / Math.Max(0.001f, l.Duration), 0f, 1f);
                const float strikeEnd = 0.28f;
                Vector2 pos;
                float lungeAmt, alpha;

                if (p < strikeEnd)
                {
                    float u = Ease.OutCubic(p / strikeEnd);
                    pos = Vector2.Lerp(l.StartPos, l.TargetPos, u);
                    lungeAmt = u;
                    alpha = 1f;
                }
                else
                {
                    float u = (p - strikeEnd) / (1f - strikeEnd);
                    float recoilX = Ease.OutCubic(u) * 42f * l.Scale;
                    float arcY = MathF.Sin(u * MathF.PI) * 20f * l.Scale;
                    pos = new Vector2(l.TargetPos.X + recoilX, l.TargetPos.Y - arcY);
                    lungeAmt = 1f - u;
                    alpha = 1f - u * u;
                }

                Color tint = Faded(ColorTracker.Lerp(l.Tint, Theme.Miss, 0.35f + 0.35f * lungeAmt), alpha);
                DrawProceduralEnemy(pos.X, pos.Y, l.Scale, tint, l.Family, l.Acc, l.Phase, windup: 1f, lunge: lungeAmt);

                if (p >= 0.16f && p <= 0.48f)
                {
                    float flash = 1f - MathF.Abs((p - 0.28f) / 0.20f);
                    float r = (18f + (p - 0.16f) * 90f) * l.Scale;
                    var hitPos = new Vector2(l.TargetPos.X - 4f, l.TargetPos.Y - 26f * l.Scale);
                    Raylib.DrawRing(hitPos, Math.Max(1f, r - 6f * l.Scale), r, 110, 250, 16, Faded(Theme.Miss, flash * 0.85f));
                    Raylib.DrawRing(hitPos, Math.Max(1f, r - 3f * l.Scale), r - 1f, 125, 235, 16, Faded(Color.White, flash * 0.7f));
                }
            }

            Raylib.BeginBlendMode(BlendMode.Additive);
            foreach (var p in activeProjectiles)
            {
                if (p.Type == ProjectileType.Orb)
                {
                    float t = Math.Clamp(1f - (p.Timer / p.TotalTime), 0f, 1f);
                    float easedT = Ease.OutCubic(t); 
                    Vector2 currentPos = Vector2.Lerp(p.StartPos, p.GetTargetPos(), easedT);
                    
                    // Draw glowing orb core
                    Raylib.DrawCircleV(currentPos, 16 * p.Size, p.Tint);
                    Raylib.DrawCircleV(currentPos, 8 * p.Size, Color.White);
                    
                    // Draw a stretching trail behind the orb
                    Vector2 trailPos = Vector2.Lerp(p.StartPos, p.GetTargetPos(), Math.Max(0, easedT - 0.15f));
                    Raylib.DrawLineEx(currentPos, trailPos, 10 * p.Size, Faded(p.Tint, 0.5f));
                }
            }
            Raylib.EndBlendMode();
        }

        enum EnemyFamily { Default, C, UpOctave, DownOctave }

        static (EnemyFamily family, int acc) GetEnemyVisual(MusicSymbol s)
        {
            EnemyFamily fam = s.Letter == 0 ? EnemyFamily.C
                            : s.MidiPitch >= 72 ? EnemyFamily.UpOctave
                            : s.MidiPitch < 58 ? EnemyFamily.DownOctave
                            : EnemyFamily.Default;
            return (fam, s.SpelledAccidental);
        }

        static Color TintColor(Color c, Color tint) => new(
            (byte)(c.R * tint.R / 255),
            (byte)(c.G * tint.G / 255),
            (byte)(c.B * tint.B / 255),
            (byte)(c.A * tint.A / 255)
        );

        // Outline helpers write into caller-provided (stackalloc'd) buffers: enemies are drawn every frame, and the
        // old versions allocated a fresh Vector2[] per enemy per frame, feeding the garbage collector.
        static Span<Vector2> PolyPts(Span<Vector2> pts, int sides, float radius, float rotDeg)
        {
            pts = pts[..sides];
            float start = rotDeg * (MathF.PI / 180f);
            float step = MathF.Tau / sides;
            for (int i = 0; i < sides; i++)
                pts[i] = new Vector2(MathF.Cos(start + i * step) * radius, MathF.Sin(start + i * step) * radius);
            return pts;
        }

        static Span<Vector2> RoundedRectPts(Span<Vector2> pts, Rectangle r, float radius, int segs = 4)
        {
            float rad = Math.Min(radius, Math.Min(r.Width, r.Height) * 0.5f);
            pts = pts[..(4 * (segs + 1))];
            Span<Vector2> centers = stackalloc Vector2[]
            {
                new(r.X + r.Width - rad, r.Y + r.Height - rad), // bottom-right
                new(r.X + rad,           r.Y + r.Height - rad), // bottom-left
                new(r.X + rad,           r.Y + rad),            // top-left
                new(r.X + r.Width - rad, r.Y + rad),            // top-right
            };
            int idx = 0;
            for (int c = 0; c < 4; c++)
            {
                float a0 = c * (MathF.PI * 0.5f);
                for (int i = 0; i <= segs; i++)
                {
                    float a = a0 + (MathF.PI * 0.5f) * (i / (float)segs);
                    pts[idx++] = centers[c] + new Vector2(MathF.Cos(a) * rad, MathF.Sin(a) * rad);
                }
            }
            return pts;
        }

        static void DrawStrokePolyRaw(ReadOnlySpan<Vector2> pts, float thick, Color col)
        {
            float r = thick * 0.5f;
            for (int i = 0; i < pts.Length; i++)
            {
                Raylib.DrawLineEx(pts[i], pts[(i + 1) % pts.Length], thick, col);
                Raylib.DrawCircleV(pts[i], r, col);
            }
        }

        static void DrawStrokePoly(ReadOnlySpan<Vector2> pts, float thick, Color col, Color rimCol, float rimPad)
        {
            DrawStrokePolyRaw(pts, thick + rimPad * 2f, rimCol);
            DrawStrokePolyRaw(pts, thick, col);
        }

        static void DrawWing(Vector2 rootTop, Vector2 rootBot, Vector2 tip, float tipRadius, Color col, Color rimCol, float rimPad)
        {
            Vector2 mid = (rootTop + rootBot) * 0.5f;
            Vector2 dir = tip - mid;
            float len = dir.Length();
            Vector2 fwd = len > 0.001f ? dir / len : new Vector2(1, 0);
            Vector2 perp = new(-fwd.Y, fwd.X);
            if (Vector2.Dot(perp, rootTop - mid) < 0f) perp = -perp;

            void DrawShape(Vector2 rt, Vector2 rb, Vector2 t, float tr, Color c)
            {
                Vector2 tipTop = t + perp * tr;
                Vector2 tipBot = t - perp * tr;
                Ui.Quad(rt, tipTop, tipBot, rb, c);
                Raylib.DrawCircleV(t, tr, c);
            }

            Vector2 topOut = Vector2.Normalize(rootTop - mid);
            Vector2 botOut = Vector2.Normalize(rootBot - mid);
            DrawShape(rootTop + topOut * rimPad, rootBot + botOut * rimPad, tip + fwd * rimPad, tipRadius + rimPad, rimCol);
            DrawShape(rootTop, rootBot, tip, tipRadius, col);
        }

        static void DrawProceduralEnemy(float x, float footY, float scale, Color tint, EnemyFamily family, int acc, float phase = 0f, float windup = 0f, float lunge = 0f)
        {
            float t = (float)Raylib.GetTime();
            float s = 46f * scale;
            float thick = Math.Max(2.5f, 4.5f * scale);
            float rimPad = Math.Max(1.6f, 2.2f * scale);
            bool attacking = windup > 0.25f || lunge > 0.01f;
            bool blink = !attacking && ((t + phase * 0.73f) % 3.4f) < 0.11f;
            float lookX = (-1.6f - windup * 2.2f - lunge * 2.2f) * scale;
            float tremble = windup > 0.8f ? MathF.Sin(t * 58f + phase) * 1.4f * scale * ((windup - 0.8f) / 0.2f) : 0f;
            x += tremble;

            Color T(int r, int g, int b, float alpha = 1f) =>
                TintColor(new Color(r, g, b, (int)Math.Clamp(255f * alpha, 0, 255)), tint);

            const float FillAlpha = 0.34f;
            Color rimCol = T(14, 16, 28, 0.85f);

            switch (family)
            {
                // =============================================================
                //  DEFAULT: Pink Hopping Square | Green Squishing Square | Lime Diamond + Spinning Spikes
                // =============================================================
                case EnemyFamily.Default when acc > 0:
                    {
                        Color outCol = T(135, 245, 25);
                        Color fillCol = T(135, 245, 25, FillAlpha);
                        Color spikeCol = T(255, 0, 225);

                        float hover = MathF.Sin(t * 6.5f + phase) * 5f * scale * (1f - windup * 0.6f);
                        float tiltDeg = MathF.Sin(t * 5f + phase) * 8f * (1f - windup * 0.5f) - windup * 12f - lunge * 16f;
                        float pulse = 1f + gameBeatPulse * 0.09f + windup * 0.06f + lunge * 0.12f;
                        float R = s * 0.53f * pulse;
                        Vector2 c = new(x, footY - s * 0.58f + hover);

                        Rlgl.PushMatrix();
                        Rlgl.Translatef(c.X, c.Y, 0f);
                        Rlgl.Rotatef(tiltDeg, 0f, 0f, 1f);

                        // Smooth angular kick on wind-up/lunge (added rather than multiplied by t so high uptime never blurs)
                        float spin = t * 1.4f + windup * 1.8f + lunge * 2.2f + phase * 0.5f;
                        float spikePulse = 1f + gameBeatPulse * 0.16f + windup * 0.22f + lunge * 0.35f;
                        for (int i = 0; i < 8; i++)
                        {
                            float ang = spin + i * (MathF.PI / 4f);
                            float a1 = ang - 0.22f, a2 = ang + 0.22f;
                            float EdgeDist(float a) => R / MathF.Max(0.2f, MathF.Abs(MathF.Cos(a)) + MathF.Abs(MathF.Sin(a)));
                            float tipR = EdgeDist(ang) + s * (i % 2 == 0 ? 0.28f : 0.18f) * spikePulse;

                            Vector2 p1 = new(MathF.Cos(a1) * EdgeDist(a1), MathF.Sin(a1) * EdgeDist(a1));
                            Vector2 p2 = new(MathF.Cos(a2) * EdgeDist(a2), MathF.Sin(a2) * EdgeDist(a2));
                            Vector2 tip = new(MathF.Cos(ang) * tipR, MathF.Sin(ang) * tipR);

                            Raylib.DrawLineEx(p1, tip, rimPad * 2f, rimCol);
                            Raylib.DrawLineEx(p2, tip, rimPad * 2f, rimCol);
                            Raylib.DrawCircleV(tip, rimPad, rimCol);
                            Raylib.DrawTriangle(tip, p2, p1, spikeCol);
                        }

                        Raylib.DrawPoly(Vector2.Zero, 4, R - thick * 0.4f, 0f, fillCol);
                        DrawStrokePoly(PolyPts(stackalloc Vector2[4], 4, R, 0f), thick, outCol, rimCol, rimPad);
                        DrawAngryFace(new Vector2(lookX, 0f), scale, outCol, happy: !attacking, blink, gameBeatPulse + windup * 0.5f + lunge * 0.8f);
                        Rlgl.PopMatrix();
                        break;
                    }
                case EnemyFamily.Default:
                    {
                        bool flat = acc < 0;
                        Color outCol = flat ? T(0, 205, 35) : T(255, 85, 210);
                        Color fillCol = flat ? T(0, 205, 35, FillAlpha) : T(255, 85, 210, FillAlpha);

                        float cycle = t * (flat ? 4.2f : 7.5f) + phase;
                        float hop = flat ? 0f : MathF.Abs(MathF.Sin(cycle)) * 9f * scale * (1f - windup * 0.7f);
                        float sx = (flat
                            ? 1.06f + MathF.Sin(cycle) * 0.08f + gameBeatPulse * 0.06f
                            : 0.96f + (1f - MathF.Abs(MathF.Sin(cycle))) * 0.08f + gameBeatPulse * 0.06f)
                            + windup * 0.10f + lunge * 0.22f;
                        float sy = (flat
                            ? 0.90f - MathF.Sin(cycle) * 0.08f - gameBeatPulse * 0.05f
                            : 0.96f + MathF.Abs(MathF.Sin(cycle)) * 0.10f - gameBeatPulse * 0.04f)
                            - windup * 0.12f - lunge * 0.16f;
                        float tiltDeg = (flat ? MathF.Sin(cycle * 0.5f) * 3.5f : MathF.Cos(cycle) * 8f) * (1f - windup * 0.6f)
                                      - windup * 11f - lunge * 18f;

                        float bw = s * sx, bh = s * sy;
                        Vector2 pivot = new(x, footY - bh * 0.5f - hop);

                        Rlgl.PushMatrix();
                        Rlgl.Translatef(pivot.X, pivot.Y, 0f);
                        Rlgl.Rotatef(tiltDeg, 0f, 0f, 1f);

                        var rect = new Rectangle(-bw / 2f, -bh / 2f, bw, bh);
                        Raylib.DrawRectangleRounded(rect, 0.22f, 8, fillCol);
                        DrawStrokePoly(RoundedRectPts(stackalloc Vector2[20], rect, Math.Min(bw, bh) * 0.11f), thick, outCol, rimCol, rimPad);
                        DrawAngryFace(new Vector2(lookX, flat ? 1.5f * scale : 0f), scale, outCol, happy: !flat && !attacking, blink, gameBeatPulse + windup * 0.45f + lunge * 0.8f);
                        Rlgl.PopMatrix();
                        break;
                    }

                // =============================================================
                //  C NOTE: Scooting Blue Triangle | Crackling Cyan C# | Breathing Wide Cb
                // =============================================================
                case EnemyFamily.C:
                    {
                        bool sharp = acc > 0, flat = acc < 0;
                        Color outCol = sharp ? T(0, 195, 255) : flat ? T(50, 85, 215) : T(0, 130, 240);
                        Color fillCol = sharp ? T(0, 195, 255, FillAlpha) : flat ? T(50, 85, 215, FillAlpha) : T(0, 130, 240, FillAlpha);

                        float scoot = MathF.Sin(t * (sharp ? 11f : flat ? 3.5f : 7f) + phase);
                        float buzzX = sharp ? MathF.Sin(t * 42f + phase) * (1.4f + windup * 1.2f) * scale : 0f;
                        float tw = s * (sharp ? 0.86f : flat ? 1.24f : 1.04f) * (1f + scoot * 0.06f + gameBeatPulse * 0.05f + windup * 0.08f + lunge * 0.22f);
                        float th = s * (sharp ? 1.28f : flat ? 0.76f : 1.02f) * (1f - scoot * 0.06f - windup * 0.10f - lunge * 0.12f);
                        float sway = scoot * (sharp ? 3.5f : 2.5f) * scale * (1f - windup * 0.6f) - (windup * 7.5f + lunge * 15f) * scale;
                        float tailWag = MathF.Sin(t * (sharp ? 14f : 7f) + phase - 0.8f) * 5f * scale;

                        Vector2 top = new(x + buzzX - tw * 0.05f + sway, footY - th);
                        Vector2 bl = new(x + buzzX - tw * 0.50f, footY);
                        Vector2 br = new(x + buzzX + tw * 0.34f, footY);
                        Vector2 knee = Vector2.Lerp(top, br, 0.80f);
                        Vector2 tail = new(x + buzzX + tw * 0.66f + tailWag, footY);

                        if (sharp)
                        {
                            Color spark = T(135, 242, 255, 0.9f);
                            float flare = 1f + windup * 0.35f + lunge * 0.6f;
                            for (int i = 0; i < 3; i++)
                            {
                                float frac = 0.25f + i * 0.25f;
                                float flicker = MathF.Sin(t * 30f + phase + i * 2.1f);
                                Vector2 lBase = Vector2.Lerp(bl, top, frac);
                                Vector2 rBase = Vector2.Lerp(knee, top, frac);
                                Vector2 lMid = lBase + new Vector2(-6f * scale * flare, (-2f + flicker * 3f) * scale);
                                Vector2 lTip = lMid + new Vector2(-7f * scale * flare, (-5f - flicker * 2f) * scale);
                                Vector2 rMid = rBase + new Vector2(6f * scale * flare, (-2f - flicker * 3f) * scale);
                                Vector2 rTip = rMid + new Vector2(7f * scale * flare, (-5f + flicker * 2f) * scale);

                                Raylib.DrawLineEx(lBase, lMid, 2.4f * scale + rimPad * 1.5f, rimCol);
                                Raylib.DrawLineEx(lMid, lTip, 2.0f * scale + rimPad * 1.5f, rimCol);
                                Raylib.DrawLineEx(rBase, rMid, 2.4f * scale + rimPad * 1.5f, rimCol);
                                Raylib.DrawLineEx(rMid, rTip, 2.0f * scale + rimPad * 1.5f, rimCol);

                                Raylib.DrawLineEx(lBase, lMid, 2.4f * scale, spark);
                                Raylib.DrawLineEx(lMid, lTip, 2.0f * scale, spark);
                                Raylib.DrawLineEx(rBase, rMid, 2.4f * scale, spark);
                                Raylib.DrawLineEx(rMid, rTip, 2.0f * scale, spark);
                            }
                        }

                        Raylib.DrawTriangle(top, bl, br, fillCol);
                        Raylib.DrawTriangle(knee, br, tail, fillCol);
                        DrawStrokePoly(stackalloc Vector2[] { bl, top, knee, tail }, thick, outCol, rimCol, rimPad);

                        Vector2 fc = new(x + buzzX + sway * 0.45f + lookX * 0.6f, footY - th * 0.40f);
                        float eyeH = blink ? 1.2f * scale : (flat ? 3.2f : 5.6f) * scale;
                        Raylib.DrawEllipse((int)(fc.X - 5.8f * scale), (int)(fc.Y - 4f * scale), 3.1f * scale, eyeH, outCol);
                        Raylib.DrawEllipse((int)(fc.X + 5.8f * scale), (int)(fc.Y - 4f * scale), 3.1f * scale, eyeH, outCol);
                        if (sharp || attacking)
                            Raylib.DrawRing(new Vector2(fc.X, fc.Y + 11.5f * scale), 4.5f * scale, (7.2f + lunge * 1.5f) * scale, 210, 330, 12, outCol);
                        else
                        {
                            float mw = (6.5f + gameBeatPulse * 1.5f) * scale;
                            Raylib.DrawLineEx(new Vector2(fc.X - mw, fc.Y + 7.5f * scale), new Vector2(fc.X + mw, fc.Y + 7.5f * scale), 3.4f * scale, outCol);
                        }
                        break;
                    }

                // =============================================================
                //  DOWN-OCTAVE: Lumbering Purple Trapezoid | Breathing Flat | Rippling Crown Sharp
                // =============================================================
                case EnemyFamily.DownOctave:
                    {
                        bool sharp = acc > 0, flat = acc < 0;
                        Color outCol = sharp ? T(225, 0, 240) : flat ? T(95, 20, 190) : T(145, 20, 240);
                        Color fillCol = sharp ? T(225, 0, 240, FillAlpha) : flat ? T(95, 20, 190, FillAlpha) : T(145, 20, 240, FillAlpha);

                        float stomp = MathF.Sin(t * (flat ? 3.8f : 5.5f) + phase);
                        float lean = stomp * (flat ? 2.5f : 5.5f) * scale * (1f - windup * 0.5f) - (windup * 8.5f + lunge * 15f) * scale;
                        float squish = MathF.Abs(stomp) * 0.08f + gameBeatPulse * 0.07f + windup * 0.10f + lunge * 0.16f;

                        float botW = s * (flat ? 1.22f : 1.04f) * (1f + squish);
                        float topW = botW * (flat ? 0.72f : 0.48f);
                        float th = s * (flat ? 0.74f : 1.14f) * (1f - squish * 0.8f);

                        Vector2 bl = new(x - botW / 2f, footY);
                        Vector2 br = new(x + botW / 2f, footY);
                        Vector2 tl = new(x - topW / 2f + lean, footY - th);
                        Vector2 tr = new(x + topW / 2f + lean, footY - th);

                        if (sharp)
                        {
                            float valleyY = footY - th * 0.88f;
                            Vector2 lv = Vector2.Lerp(bl, tl, 0.88f);
                            Vector2 rv = Vector2.Lerp(br, tr, 0.88f);
                            Vector2 v1 = Vector2.Lerp(lv, rv, 0.34f);
                            Vector2 v2 = Vector2.Lerp(lv, rv, 0.66f);

                            float w1 = MathF.Sin(t * 9.5f + phase) * 3.2f * scale;
                            float w2 = MathF.Sin(t * 9.5f + phase + 1.3f) * 4.0f * scale;
                            float w3 = MathF.Sin(t * 9.5f + phase + 2.6f) * 3.2f * scale;

                            Vector2 p1 = new(lv.X + 2f * scale, valleyY - (12f + windup * 4f) * scale + w1);
                            Vector2 p2 = new((lv.X + rv.X) * 0.5f + lean * 0.25f, valleyY - (21f + windup * 5f + lunge * 6f) * scale + w2);
                            Vector2 p3 = new(rv.X - 2f * scale, valleyY - (12f + windup * 4f) * scale + w3);

                            Ui.Quad(lv, rv, br, bl, fillCol);
                            Raylib.DrawTriangle(p1, lv, v1, fillCol);
                            Raylib.DrawTriangle(p2, v1, v2, fillCol);
                            Raylib.DrawTriangle(p3, v2, rv, fillCol);

                            DrawStrokePoly(stackalloc Vector2[] { bl, lv, p1, v1, p2, v2, p3, rv, br }, thick, outCol, rimCol, rimPad);
                        }
                        else
                        {
                            Ui.Quad(tl, tr, br, bl, fillCol);
                            DrawStrokePoly(stackalloc Vector2[] { bl, tl, tr, br }, thick, outCol, rimCol, rimPad);
                        }

                        Vector2 fc = new(x + lean * 0.45f + lookX * 0.5f, footY - th * 0.44f);
                        float ew = 7.5f * scale;
                        float eh = (blink ? 2.0f : 7.5f) * scale;
                        Raylib.DrawTriangle(new Vector2(fc.X - 3 * scale, fc.Y - eh), new Vector2(fc.X - 3 * scale - ew, fc.Y - eh * 0.22f), new Vector2(fc.X - 3 * scale - ew, fc.Y), outCol);
                        Raylib.DrawTriangle(new Vector2(fc.X - 3 * scale, fc.Y - eh), new Vector2(fc.X - 3 * scale - ew, fc.Y), new Vector2(fc.X - 3 * scale, fc.Y), outCol);
                        Raylib.DrawTriangle(new Vector2(fc.X + 3 * scale, fc.Y - eh), new Vector2(fc.X + 3 * scale, fc.Y), new Vector2(fc.X + 3 * scale + ew, fc.Y), outCol);
                        Raylib.DrawTriangle(new Vector2(fc.X + 3 * scale, fc.Y - eh), new Vector2(fc.X + 3 * scale + ew, fc.Y), new Vector2(fc.X + 3 * scale + ew, fc.Y - eh * 0.22f), outCol);

                        if (flat && !attacking)
                        {
                            float mw = (8.5f + MathF.Sin(t * 3.8f + phase) * 1.8f) * scale;
                            Raylib.DrawLineEx(new Vector2(fc.X - mw, fc.Y + 9 * scale), new Vector2(fc.X + mw, fc.Y + 9 * scale), 3.5f * scale, outCol);
                        }
                        else
                        {
                            float mr = (7.2f + gameBeatPulse * 1.4f + windup * 2.2f + lunge * 3.5f) * scale;
                            Raylib.DrawCircleSector(new Vector2(fc.X, fc.Y + 13 * scale), mr, 180, 360, 12, outCol);
                        }
                        break;
                    }

                // =============================================================
                //  UP-OCTAVE: Winged Orange Hexagon | Winged Red Circle (flat) | Winged Yellow 6-Point Star (sharp)
                // =============================================================
                case EnemyFamily.UpOctave when acc > 0:
                    {
                        Color outCol = T(255, 210, 0);
                        Color fillCol = T(255, 210, 0, FillAlpha);

                        float flapAngle = MathF.Sin(t * 15f + phase);
                        float bob = MathF.Sin(t * 7.5f + phase) * 5.5f * scale * (1f - windup * 0.6f);
                        float tiltDeg = MathF.Cos(t * 7.5f + phase) * 6f * (1f - windup * 0.5f) - windup * 13f - lunge * 20f;
                        float pulse = 1f + gameBeatPulse * 0.10f + windup * 0.06f + lunge * 0.12f;

                        Vector2 c = new(x, footY - s * 0.62f + bob);
                        float rOuter = s * 0.54f * pulse;
                        float rInner = s * 0.31f * pulse;

                        Rlgl.PushMatrix();
                        Rlgl.Translatef(c.X, c.Y, 0f);
                        Rlgl.Rotatef(tiltDeg, 0f, 0f, 1f);

                        float wingY = (flapAngle * 8.5f * (1f - windup * 0.5f) - windup * 7.5f + lunge * 12f) * scale;
                        float wingSpan = s * (0.80f + windup * 0.08f);
                        DrawWing(new Vector2(-rInner, -4.5f * scale), new Vector2(-rInner, 4.5f * scale), new Vector2(-wingSpan, wingY), 2.8f * scale, outCol, rimCol, rimPad);
                        DrawWing(new Vector2(rInner, -4.5f * scale), new Vector2(rInner, 4.5f * scale), new Vector2(wingSpan, wingY), 2.8f * scale, outCol, rimCol, rimPad);

                        Span<Vector2> starPts = stackalloc Vector2[12];
                        for (int i = 0; i < 12; i++)
                        {
                            float a = -MathF.PI * 0.5f + i * (MathF.PI / 6f);
                            float shimmer = (i % 2 == 0) ? (1f + MathF.Sin(t * 12f + phase + i) * 0.06f + lunge * 0.10f) : 1f;
                            float r = (i % 2 == 0 ? rOuter : rInner) * shimmer;
                            starPts[i] = new Vector2(MathF.Cos(a) * r, MathF.Sin(a) * r);
                        }

                        for (int i = 0; i < 12; i++)
                            Raylib.DrawTriangle(Vector2.Zero, starPts[(i + 1) % 12], starPts[i], fillCol);
                        DrawStrokePoly(starPts, thick, outCol, rimCol, rimPad);

                        DrawSurprisedFace(new Vector2(lookX * 0.7f, 0f), scale, outCol, blink, gameBeatPulse + windup * 0.5f + lunge * 0.9f, flapAngle);
                        Rlgl.PopMatrix();
                        break;
                    }
                case EnemyFamily.UpOctave:
                    {
                        bool flat = acc < 0;
                        Color outCol = flat ? T(255, 45, 10) : T(255, 118, 22);
                        Color fillCol = flat ? T(255, 45, 10, FillAlpha) : T(255, 118, 22, FillAlpha);

                        float flapSpeed = flat ? 9.5f : 14f;
                        float flap = MathF.Sin(t * flapSpeed + phase);
                        float bob = MathF.Sin(t * (flapSpeed * 0.5f) + phase - 0.6f) * (flat ? 4f : 6f) * scale * (1f - windup * 0.6f);
                        float tiltDeg = MathF.Cos(t * (flapSpeed * 0.5f) + phase) * 5.5f * (1f - windup * 0.5f) - windup * 13f - lunge * 20f;
                        float squash = 1f + gameBeatPulse * 0.08f + windup * 0.06f + lunge * 0.12f;

                        Vector2 c = new(x, footY - s * 0.58f + bob);
                        float bodyR = s * (flat ? 0.43f : 0.46f) * squash;
                        float attachX = flat ? bodyR * 0.94f : bodyR * 0.84f;
                        float wingSpan = s * ((flat ? 0.74f : 0.84f) + windup * 0.08f);
                        float wingY = (flap * (flat ? 6.5f : 9f) * (1f - windup * 0.5f) + (flat ? 2f : 0f) - windup * 7.5f + lunge * 12f) * scale;

                        Rlgl.PushMatrix();
                        Rlgl.Translatef(c.X, c.Y, 0f);
                        Rlgl.Rotatef(tiltDeg, 0f, 0f, 1f);

                        DrawWing(new Vector2(-attachX, -5.5f * scale), new Vector2(-attachX, 5.5f * scale), new Vector2(-wingSpan, wingY), 3.0f * scale, outCol, rimCol, rimPad);
                        DrawWing(new Vector2(attachX, -5.5f * scale), new Vector2(attachX, 5.5f * scale), new Vector2(wingSpan, wingY), 3.0f * scale, outCol, rimCol, rimPad);

                        if (flat)
                        {
                            Raylib.DrawCircleV(Vector2.Zero, bodyR - thick * 0.4f, fillCol);
                            Raylib.DrawRing(Vector2.Zero, bodyR - thick - rimPad * 0.7f, bodyR + rimPad, 0, 360, 28, rimCol);
                            Raylib.DrawRing(Vector2.Zero, bodyR - thick, bodyR, 0, 360, 28, outCol);
                        }
                        else
                        {
                            Raylib.DrawPoly(Vector2.Zero, 6, bodyR - thick * 0.4f, 30f, fillCol);
                            DrawStrokePoly(PolyPts(stackalloc Vector2[6], 6, bodyR, 30f), thick, outCol, rimCol, rimPad);
                        }

                        DrawSurprisedFace(new Vector2(lookX * 0.7f, 0f), scale, outCol, blink, gameBeatPulse + windup * 0.5f + lunge * 0.9f, flap);
                        Rlgl.PopMatrix();
                        break;
                    }
            }
        }

        static void DrawAngryFace(Vector2 c, float scale, Color col, bool happy, bool blink, float pulse)
        {
            float ew = 7.5f * scale;
            float eh = (blink ? 2.2f : 7.5f) * scale;
            Raylib.DrawTriangle(c + new Vector2(-10 * scale, -eh), c + new Vector2(-10 * scale, 0), c + new Vector2(-10 * scale + ew, 0), col);
            Raylib.DrawTriangle(c + new Vector2(10 * scale, -eh), c + new Vector2(10 * scale - ew, 0), c + new Vector2(10 * scale, 0), col);

            float mr = (8.2f + pulse * 1.4f) * scale;
            if (happy)
                Raylib.DrawCircleSector(c + new Vector2(0, 4.5f * scale), mr, 0, 180, 14, col);
            else
                Raylib.DrawCircleSector(c + new Vector2(0, 12.5f * scale), mr, 180, 360, 14, col);
        }

        static void DrawSurprisedFace(Vector2 c, float scale, Color col, bool blink, float pulse, float flap)
        {
            float ew = 3.2f * scale;
            float eh = (blink ? 2.2f : 9.5f) * scale;
            float ey = blink ? -4.5f * scale : -9f * scale;
            Raylib.DrawRectangleRec(new Rectangle(c.X - 6.5f * scale - ew / 2f, c.Y + ey, ew, eh), col);
            Raylib.DrawRectangleRec(new Rectangle(c.X + 6.5f * scale - ew / 2f, c.Y + ey, ew, eh), col);

            float mouthR = (3.4f + pulse * 0.9f + MathF.Max(0f, flap) * 0.6f) * scale;
            Raylib.DrawCircleV(c + new Vector2(0, 6.5f * scale), mouthR, col);
        }

        // ------------------------------------------------------------------
        //  Key-signature hints
        //  A note like F# in G major is written as a plain F (the key signature supplies the sharp). With hints on,
        //  a translucent gold sharp slides out from behind the notehead shortly before the note arrives, glints
        //  once, then dissolves just before the hit, while the matching sharp in the key signature warms up.
        // ------------------------------------------------------------------
        static readonly float[,] keySigHintGlow = new float[2, 7];   // [treble/bass, letter] -> 0..1

        /// <summary>
        /// Where a note is in its hint animation. alpha: overall visibility (0..1); appear: 0..1 as it slides out;
        /// glint: 1 -> 0 over the brief flash once it has settled. False when no hint should show.
        /// </summary>
        static bool KeyHintState(MusicSymbol s, out float alpha, out float appear, out float glint)
        {
            alpha = appear = glint = 0f;
            if (s.KeyImpliedAccidental == 0 || keyHintsTransition < 0.01f) return false;
            if (!s.IsPlayable || s.IsHit || s.IsMissed || s.Skipped) return false;

            // About two beats of warning, kept between 0.7 s (fast songs) and 1.6 s (slow ones)
            float lead = Math.Clamp(2f * chart.SecondsPerBeat(Math.Max(0f, levelTimer)), 0.7f, 1.6f);
            float until = s.TimeSeconds - levelTimer;
            if (until <= 0f || until >= lead) return false;

            float u = 1f - until / lead;                                    // 0 = starts appearing, 1 = hit
            appear = Ease.OutCubic(u / 0.3f);                               // slides out over the first 30%
            float fade = u < 0.62f ? 1f : 1f - Ease.InOutCubic((u - 0.62f) / 0.38f);   // gone by the hit
            alpha = appear * fade * keyHintsTransition;
            glint = u >= 0.2f && u < 0.48f ? 1f - (u - 0.2f) / 0.28f : 0f;
            return alpha > 0.01f;
        }

        static void DrawKeyHint(MusicSymbol s, float x, float y, float a, Color baseCol, float alpha, float appear, float glint)
        {
            var tex = s.KeyImpliedAccidental > 0 ? texSharp : texFlat;
            bool nearBarline = IsAccidentalNearBarline(s, x);
            float offset = (nearBarline ? 30f : 35f) + (ChordMateAccidentalClose(s) ? 20f : 0f);
            float sizeK = nearBarline ? 0.78f : 1f;

            // Emerges from behind the notehead: slides left, grows with a little overshoot
            var pos = new Vector2(x - offset + (1f - appear) * 20f, y);
            float scale = AccScale * sizeK * (0.7f + 0.3f * Ease.OutBack(appear)) * (1f + gameBeatPulse * 0.05f);
            Color tint = ColorTracker.Lerp(baseCol, Theme.Gold, 0.6f);

            // One soft glint as it settles: a faint halo and a thin expanding ring
            if (glint > 0f)
            {
                float k = 1f - glint;
                Raylib.DrawCircleV(pos, 15f * sizeK + k * 6f, Faded(Theme.Gold, 0.16f * glint * alpha * a));
                float r = (14f + k * 16f) * sizeK;
                Raylib.DrawRing(pos, r - 1.5f, r, 0, 360, 32, Faded(Theme.Gold, 0.45f * glint * alpha * a));
            }

            Ui.TextureCentered(tex, pos.X, pos.Y, scale, Faded(tint, 0.6f * alpha * a));
        }

        /// <summary>True if another note of the same chord prints (or hints) an accidental close enough to collide.</summary>
        static bool ChordMateAccidentalClose(MusicSymbol s)
        {
            if (s.ChordID == -1) return false;
            var syms = chart.Symbols;
            for (int i = FirstSymbolAtOrAfter(s.TimeSeconds - 0.002f); i < syms.Count; i++)
            {
                var o = syms[i];
                if (o.TimeSeconds > s.TimeSeconds + 0.002f) break;
                if (o == s || o.IsRest || o.ChordID != s.ChordID || o.OnBassStaff != s.OnBassStaff) continue;
                int gap = Math.Abs(o.TrebleStep - s.TrebleStep);
                if (o.AccidentalToDraw != 0 && gap <= 5) return true;
                // Two hints a 2nd/3rd apart: the lower note's hint steps aside
                if (o.KeyImpliedAccidental != 0 && o.TrebleStep < s.TrebleStep && gap <= 3) return true;
            }
            return false;
        }

        /// <summary>Per-frame: how strongly each key-signature accidental should glow for the hints now showing.</summary>
        static void UpdateKeySigHintGlow()
        {
            Array.Clear(keySigHintGlow);
            if (keyHintsTransition < 0.01f || chart.Symbols.Count == 0) return;
            var syms = chart.Symbols;
            for (int i = FirstSymbolAtOrAfter(levelTimer); i < syms.Count; i++)
            {
                var s = syms[i];
                if (s.TimeSeconds > levelTimer + 1.7f) break;   // longest hint lead is 1.6 s
                if (s.KeyImpliedAccidental == 0 || s.IsGhost) continue;
                if (!KeyHintState(s, out float alpha, out _, out _)) continue;
                int staff = s.OnBassStaff && bassClefTransition > 0.5f ? 1 : 0;
                keySigHintGlow[staff, s.Letter] = Math.Max(keySigHintGlow[staff, s.Letter], alpha);
            }
        }

        static void DrawSymbols()
        {
            foreach (var s in chart.Symbols)
            {
                if (s.IsGhost) continue;   // chord-zone notes are drawn by DrawZones
                if (s.IsHit && !s.HasTie && !s.IsTiedTail) continue;
                float x = SymbolX(s);
                if (x > screenWidth + 50) { if (s.IsRest) continue; break; }   // rests are drawn offset, so don't stop at them
                if (x < -50) continue;

                float a = Opacity(x) / 255f;
                if (a <= 0) continue;
                DrawSymbol(s, x, a);
            }
        }

        static void DrawLowNoteBrackets()
        {
            DrawGuideBrackets(lowNoteSpans, false, lowNoteGuideTransition * (1f - bassClefTransition));
            DrawGuideBrackets(highNoteSpans, true, highNoteGuideTransition);
        }

        /// <summary>
        /// "8vb" (low guide) / "8va" (high guide) dashed bracket over a run of guided notes. The 8vb bracket sits above
        /// the stave; the 8va one above the highest note of its run. Both end in a downward hook.
        /// </summary>
        static void DrawGuideBrackets(List<LowNoteSpan> spans, bool high, float masterAlpha)
        {
            if (masterAlpha <= 0.01f || spans.Count == 0) return;

            Color guideCol = Theme.Perfect;
            const float fontSize = 24f;
            const float dashLen = 8f, dashStep = 14f;
            const float hookLen = 12f;
            Func<MusicSymbol, bool> isGuide = high ? IsHighGuideNote : IsLowGuideNote;

            foreach (var span in spans)
            {
                float rawStartX = SymbolX(span.FirstSymbol) - 22f;
                if (rawStartX > screenWidth + 50f) break; // spans are sorted in time order

                float rawEndX = SymbolX(span.EndSymbol) + 24f;
                if (rawEndX < hitZoneX - 90f) continue;

                // Hide the bracket once every guided note inside it has been hit
                bool anyUnhit = false;
                for (int i = span.FirstIdx; i <= span.LastIdx; i++)
                {
                    var sym = chart.Symbols[i];
                    if (isGuide(sym) && !sym.IsHit) { anyUnhit = true; break; }
                }
                if (!anyUnhit) continue;

                // Sit cleanly above the top treble line, lifting if a note in the span goes above the stave
                // (high spans always do; their bracket clears the highest note's tag room)
                float bracketY = high
                    ? trebleY + span.MinTrebleStep * StepSpacing - 46f
                    : Math.Min(trebleY - 34f, trebleY + span.MinTrebleStep * StepSpacing - 26f);

                string tag = high ? "8va" : "8vb";
                var tagSize = Ui.Measure(tag, fontSize, Ui.Body);

                // Pin the tag at the hit line while the passage is crossing it, then glide off with the final note
                float labelX = Math.Max(rawStartX, hitZoneX - 22f);
                labelX = Math.Min(labelX, rawEndX - tagSize.X - 8f);

                float labelAlpha = Opacity(labelX + tagSize.X * 0.5f) / 255f * masterAlpha;
                if (labelAlpha > 0.01f)
                {
                    float ty = bracketY - tagSize.Y * 0.5f;
                    Ui.Text(tag, labelX + 1f, ty + 1f, fontSize, Faded(Color.Black, 0.35f * labelAlpha), Ui.Body);
                    Ui.Text(tag, labelX, ty, fontSize, Faded(guideCol, 0.72f * labelAlpha), Ui.Body);
                }

                // Dashed horizontal line (phase anchored to rawStartX so dashes scroll smoothly with the notes)
                float dashStartX = labelX + tagSize.X + 8f;
                float drawEndX = Math.Min(rawEndX, screenWidth);
                if (drawEndX > dashStartX + 4f)
                {
                    float firstDash = rawStartX + MathF.Floor((dashStartX - rawStartX) / dashStep) * dashStep;
                    for (float dx = firstDash; dx < drawEndX; dx += dashStep)
                    {
                        float x0 = Math.Max(dx, dashStartX);
                        float x1 = Math.Min(dx + dashLen, drawEndX);
                        if (x1 <= x0) continue;

                        float segAlpha = Opacity((x0 + x1) * 0.5f) / 255f * masterAlpha;
                        if (segAlpha <= 0.01f) continue;

                        Raylib.DrawLineEx(new Vector2(x0, bracketY), new Vector2(x1, bracketY), 2.5f, Faded(guideCol, 0.55f * segAlpha));
                    }
                }

                // Vertical downward hook closing the end of the passage
                if (rawEndX <= screenWidth && rawEndX >= dashStartX)
                {
                    float endAlpha = Opacity(rawEndX) / 255f * masterAlpha;
                    if (endAlpha > 0.01f)
                        Raylib.DrawLineEx(new Vector2(rawEndX, bracketY - 1f), new Vector2(rawEndX, bracketY + hookLen), 2.5f, Faded(guideCol, 0.62f * endAlpha));
                }
            }
        }

        /// <summary>
        /// When a guide's name triangle shows up: about 2.5 beats before the note (0.8 to 1.8 s), sliding and growing
        /// in over the first 30% like the key-signature hint, then staying until the note is played.
        /// </summary>
        static float GuideHintAppear(MusicSymbol s)
        {
            float lead = Math.Clamp(2.5f * chart.SecondsPerBeat(Math.Max(0f, levelTimer)), 0.8f, 1.8f);
            float until = s.TimeSeconds - levelTimer;
            if (until >= lead) return 0f;
            float u = 1f - Math.Max(0f, until) / lead;
            return Ease.OutCubic(Math.Clamp(u / 0.3f, 0f, 1f));
        }

        /// <summary>
        /// Octave guide for a note far off the treble stave: a ghost notehead an octave toward the stave (up for low
        /// notes, down for high ones), a dashed tether to it, and a small cyan name triangle on the far side of the note.
        /// </summary>
        static void DrawOctaveGuide(MusicSymbol s, float x, float y, float guideAlpha, bool high)
        {
            int echoStep = s.TrebleStep + (high ? 7 : -7);
            float echoY = trebleY + echoStep * StepSpacing;
            Color guideCol = Theme.Perfect;

            // 1. Vertical dashed tether connecting the note to its octave position
            float from = Math.Min(echoY, y) + 14f, to = Math.Max(echoY, y) - 14f;
            for (float ty = from; ty < to; ty += 12)
                Raylib.DrawLineEx(new Vector2(x, ty), new Vector2(x, Math.Min(ty + 6, to)), 2f, Faded(guideCol, 0.45f * guideAlpha));

            // 2. Spectral octave notehead
            var echoHead = s.Type == SymbolType.Whole ? texHeadSemibreve : s.Type == SymbolType.Half ? texHeadMinim : texHeadCrotchet;
            Ui.TextureCentered(echoHead, x, echoY, NoteScale * 0.85f, Faded(guideCol, 0.38f * guideAlpha));
            Raylib.DrawRing(new Vector2(x, echoY), 15f, 17.5f, 0, 360, 24, Faded(Color.White, 0.45f * guideAlpha));

            // 3. Small translucent cyan note-name triangle pointing at the note from outside the stave, fading in late
            float appear = GuideHintAppear(s);
            if (appear > 0.01f)
                ProceduralDecorations.DrawOctaveHint(new Vector2(x, y), s.Letter, s.SpelledAccidental, 0.9f * guideAlpha * appear, appear, high);
        }

        static void DrawSymbol(MusicSymbol s, float x, float a)
        {
                // Additive blending is switched on per note and always switched off again (it used to stay on when a
                // note was skipped, which leaked into everything drawn after it).
                bool noteAdditive = s.CustomColor?.IsAdditive ?? noteColor.IsAdditive;
                if (noteAdditive) Raylib.BeginBlendMode(BlendMode.Additive);
                try { DrawSymbolBody(s, x, a); }
                finally { if (noteAdditive) Raylib.EndBlendMode(); }
        }

        static void DrawSymbolBody(MusicSymbol s, float x, float a)
        {
            {
                s.CustomColor?.Update(levelTimer);
                Color baseCol = s.CustomColor?.Current ?? noteColor.Current;
                
                // Dim the note to a translucent grey if it has been hit
                Color col = s.IsGhost ? new Color(baseCol.R, baseCol.G, baseCol.B, (int)(100 * a))
                          : s.IsMissed ? new Color(255, 40, 40, (int)(255 * a))
                          : s.IsHit ? new Color(130, 130, 140, (int)(120 * a)) 
                          : Faded(baseCol, a);

                if (s.IsRest)
                {
                    Texture2D tex = s.Type switch
                    {
                        SymbolType.Whole => texRestWhole, SymbolType.Half => texRestHalf,
                        SymbolType.Eighth => texRestEighth,
                        SymbolType.Sixteenth => texRestSixteenth.Id != 0 ? texRestSixteenth : texRestEighth,
                        _ => texRestQuarter
                    };
                    float rx = x;
                    float ry = (s.OnBassStaff ? bassY : trebleY) + 4 * StepSpacing
                             + (s.Type == SymbolType.Whole ? 2.4f : s.Type == SymbolType.Half ? 2.4f : 0f);
                    if (s.OnBassStaff || s.HideWhenSingleStave)
                    {
                        if (bassClefTransition < 0.01f) return;
                        col = Faded(col, bassClefTransition);
                    }
                    
                    // Subtle 6% beat pulse on rests
                    float restPulse = 1f + gameBeatPulse * 0.06f;
                    Ui.TextureCentered(tex, rx, ry, RestScale * restPulse, col);
                    if (s.IsDotted) Raylib.DrawCircleV(new Vector2(rx + 25, ry), 4, col);
                    return;
                }

                float y = NoteY(s);
                
                // Only draw the physical note features if it is NOT the exploded head note.
                // Tails keep their features so you can see them greyed out!
                bool drawFeatures = !s.IsHit || s.IsTiedTail;

                if (drawFeatures)
                {
                    // --- OCTAVE GUIDES (World 1 Assist) ---
                    // Low: treble notes below middle C while on a single stave. High: treble notes above A5.
                    if (s.IsPlayable && !s.IsHit)
                    {
                        float lowAlpha = lowNoteGuideTransition * (1f - bassClefTransition) * a;
                        float highAlpha = highNoteGuideTransition * a;
                        if (lowAlpha > 0.01f && IsLowGuideNote(s)) DrawOctaveGuide(s, x, y, lowAlpha, false);
                        else if (highAlpha > 0.01f && IsHighGuideNote(s)) DrawOctaveGuide(s, x, y, highAlpha, true);
                    }

                    Color ledgerCol = Faded(staveColor.Current, s.IsHit ? a * 0.45f : a);
                    DrawLedgerLines(x, 25, s.TrebleStep, s.BassStep, ledgerCol);

                    if (s.AccidentalToDraw != 0)
                    {
                        var acc = s.AccidentalToDraw == 1 ? texSharp : s.AccidentalToDraw == -1 ? texFlat : texNatural;
                        bool nearBarline = IsAccidentalNearBarline(s, x);
                        
                        // Shrink to 78% if near a barline, and pulse by 6% on the beat
                        float accScale = AccScale * (nearBarline ? 0.78f : 1f) * (1f + gameBeatPulse * 0.06f);
                        // Tuck slightly closer to the notehead (30px vs 35px) when smaller for extra clearance
                        float accOffset = nearBarline ? 30f : 35f;
                        
                        Ui.TextureCentered(acc, x - accOffset, y, accScale, col);
                    }
                    else if (s.KeyImpliedAccidental != 0 && KeyHintState(s, out float hintAlpha, out float hintAppear, out float hintGlint))
                    {
                        DrawKeyHint(s, x, y, a, baseCol, hintAlpha, hintAppear, hintGlint);
                    }

                    float until = s.TimeSeconds - levelTimer;
                    if (s.IsPlayable && !s.IsMissed && !s.Skipped && until > 0 && until < 0.5f)
                    {
                        float k = until / 0.5f;
                        float r = 22 + 60 * k;
                        Raylib.DrawRing(new Vector2(x, y), r - 3, r, 0, 360, 40, Faded(Color.White, (1 - k) * 0.7f * a));
                    }

                    var head = s.Type == SymbolType.Whole ? texHeadSemibreve : s.Type == SymbolType.Half ? texHeadMinim : texHeadCrotchet;
                    Ui.TextureCentered(head, x, y, NoteScale, col);
                }

                // Ties are drawn regardless of drawFeatures, so a hit head note still casts a grey tie to its tail
                if (s.HasTie)
                {
                    float endTime = s.TimeSeconds + s.TieDurationSeconds;
                    float endX = NoteX(endTime);

                    // If the tied tail on the next barline was shifted left, land the tie on its shifted X
                    foreach (var next in chart.Symbols)
                    {
                        if (next.TimeSeconds < endTime - 0.02f) continue;
                        if (next.TimeSeconds > endTime + 0.02f) break;
                        if (next.IsTiedTail && next.MidiPitch == s.MidiPitch && next.OnBassStaff == s.OnBassStaff)
                        {
                            endX = SymbolX(next);
                            break;
                        }
                    }

                    Vector2 p1 = new(x + 15, y + 15), p3 = new(endX - 15, y + 15), p2 = new((p1.X + p3.X) / 2, y + 35);
                    Raylib.DrawSplineSegmentBezierQuadratic(p1, p2, p3, 3, col);
                }

                if (drawFeatures)
                {
                    if (s.Type != SymbolType.Whole && s.BeamGroupID == -1 && !s.IsGhost && s.DrawsStem)
                    {
                        int dy = s.IsStemDown ? 110 : -110, dx = s.IsStemDown ? -18 : 15;
                        float fromY = s.StemFrom != null ? NoteY(s.StemFrom) : y;
                        float tipY = y + dy;

                        // Standard engraving: stems on extreme ledger lines extend to the middle line (step 4)
                        float midLineY = (s.OnBassStaff && bassClefTransition > 0.5f ? bassY : trebleY) + 4 * StepSpacing;
                        if (!s.IsStemDown && tipY > midLineY) tipY = midLineY;
                        else if (s.IsStemDown && tipY < midLineY) tipY = midLineY;

                        Vector2 stemBase = new(x + dx, fromY), tip = new(x + dx, tipY);
                        Raylib.DrawLineEx(stemBase, tip, 4, col);
                        if (s.Type is SymbolType.Eighth or SymbolType.Sixteenth)
                        {
                            float flagX = tip.X;
                            float flagY = s.IsStemDown ? tip.Y - Program.texFlagQuaver.Height : tip.Y;
                            Vector2 flagPos = new Vector2(flagX, flagY);

                            float sourceHeight = s.IsStemDown ? -Program.texFlagQuaver.Height : Program.texFlagQuaver.Height;
                            Rectangle sourceRec = new Rectangle(0, 0, Program.texFlagQuaver.Width, sourceHeight);
                            Raylib.DrawTextureRec(Program.texFlagQuaver, sourceRec, flagPos, col);

                            if (s.Type == SymbolType.Sixteenth)
                            {
                                int off = s.IsStemDown ? -35 : 35; 
                                Vector2 secondFlagPos = new Vector2(flagX, flagY + off);
                                Raylib.DrawTextureRec(Program.texFlagQuaver, sourceRec, secondFlagPos, col);
                            }
                        }
                    }
                    if (s.IsDotted) Raylib.DrawCircleV(new Vector2(x + 40, y), 4, col);
                }
            }
        }

        /// <summary>Shows which notes you're holding right on the hit line.</summary>
        static void DrawHeldKeys()
        {
            foreach (int p in heldPitches)
            {
                MusicSymbol? match = null;
                foreach (var s in chart.Symbols)
                {
                    if (s.TimeSeconds > levelTimer + HitWindow) break;
                    if (!s.IsRest && s.MidiPitch == p && s.TimeSeconds >= levelTimer - HitWindow)
                    {
                        match = s;
                        break;
                    }
                }
                var (tStep, bStep) = match != null
                    ? (match.TrebleStep, match.BassStep)
                    : StaffMath.Steps(p, chart.KeySignature, chart.IsMinor);
                bool leftHand = keyHand.TryGetValue(p, out bool h) ? h : p < 60;
                float y = StaffY(tStep, bStep);
                Color fill = !twoHandedNow ? Char1Color : leftHand ? Char2Color : Char1Color;
                Raylib.DrawRectangleRounded(new Rectangle(hitZoneX - 34, y - 9, 68, 18), 1f, 8, Faded(fill, 0.55f));
                Raylib.DrawRectangleRoundedLinesEx(new Rectangle(hitZoneX - 34, y - 9, 68, 18), 1f, 8, 2, Faded(Color.White, 0.7f));
            }
        }

        static void DrawSlashes()
        {
            Raylib.BeginBlendMode(BlendMode.Additive);
            foreach (var (a, b, life, col) in slashes)
            {
                float t = life / 0.14f;
                Raylib.DrawLineEx(a, b, 10 * t + 2, Faded(col, t));
                Raylib.DrawLineEx(a, b, 3, Faded(Color.White, t));
            }
            Raylib.EndBlendMode();
        }

        // =====================================================================
        //  HUD
        // =====================================================================
        // HUD string caches: rebuilt only when the underlying value changes (see DrawHud).
        static string? accuracyTextCache; static long accuracyTextKey = long.MinValue;
        static string? comboTextCache; static long comboTextKey = long.MinValue;
        static string? scoreTextCache; static long scoreTextKey = long.MinValue;
        static string? practicePillTextCache; static long practicePillTextKey = long.MinValue;
        static string? freestyleTagTextCache; static long freestyleTagTextKey = long.MinValue;

        static void DrawHud()
        {
            bool editorOpen = editor.IsOpen;
            int right = editorOpen ? screenWidth - editor.PanelWidth - 24 : screenWidth - 30;

            // Cached HUD strings: rebuilding these every frame garbage-collects dozens of small strings per second.
            static string Cached(ref string? cache, ref long cacheKey, long key, Func<string> build)
            {
                if (cache == null || cacheKey != key) { cache = build(); cacheKey = key; }
                return cache;
            }
            string accuracyText = Cached(ref accuracyTextCache, ref accuracyTextKey,
                (long)MathF.Round(Accuracy * 100f), () => $"{Accuracy:0.00}%");
            string comboText = Cached(ref comboTextCache, ref comboTextKey, combo, () => $"{combo}x");
            string practicePillText = Cached(ref practicePillTextCache, ref practicePillTextKey,
                ((long)activePracticeBpm << 24) ^ (activePracticeSkill.Name?.GetHashCode() ?? 0),
                () => $"PRACTICE  •  {activePracticeSkill.Name}  •  {activePracticeBpm} BPM");

            // Song progress along the very top
            float progress = Math.Clamp((levelTimer + chart.LeadIn) / Math.Max(0.1f, levelEndTime + chart.LeadIn), 0f, 1f);
            Raylib.DrawRectangle(0, 0, screenWidth, 6, new Color(0, 0, 0, 120));
            Raylib.DrawRectangle(0, 0, (int)(screenWidth * progress), 6, Theme.Accent);

            // Health bar (Story) or No-Fail Practice Pill (Practice Mode)
            float ratio = Math.Clamp(displayHealth / MaxHealth, 0f, 1f);
            if (isPracticeRun)
            {
                var pill = new Rectangle(30, 18, 540, 36);
                Raylib.DrawRectangleRounded(pill, 0.5f, 10, new Color(14, 18, 32, 210));
                Raylib.DrawRectangleRoundedLinesEx(pill, 0.5f, 10, 2f, Theme.WithAlpha(Theme.Perfect, 0.85f));

                int beatInBar = (((int)Math.Floor(chart.BeatPosition(levelTimer)) % chart.TimeSigNum) + chart.TimeSigNum) % chart.TimeSigNum;
                Color dotCol = beatInBar == 0 ? Theme.Gold : Color.White;
                float dotR = 6.5f + gameBeatPulse * 3.5f;
                Raylib.DrawCircleV(new Vector2(pill.X + 22, pill.Y + pill.Height / 2f), dotR, dotCol);

                string label = Ui.Fit(practicePillText, pill.Width - 52, 21, Ui.Body);
                Ui.Text(label, pill.X + 40, pill.Y + 7, 21, Theme.Text, Ui.Body);
            }
            else
            {
                var hb = new Rectangle(30, 26, 520, 20);
                Color hcol = ratio > 0.5f ? Theme.Good : ratio > 0.2f ? Theme.Okay : Theme.Miss;
                Raylib.DrawRectangleRounded(hb, 1f, 10, new Color(0, 0, 0, 150));
                if (ratio > 0.01f)
                    Raylib.DrawRectangleRounded(new Rectangle(hb.X, hb.Y, hb.Width * ratio, hb.Height), 1f, 10, hcol);
                Raylib.DrawRectangleRoundedLinesEx(hb, 1f, 10, 2, new Color(255, 255, 255, 160));
            }

            if (Ui.Button(new Rectangle(30, 62, 64, 48), "II", true, 26, "pause")) isPaused = true;
            if (autoplay) Ui.Text("AUTOPLAY", 110, 72, 26, Theme.Gold);

            // Score + accuracy (top right, osu! style)
            string scoreText = Cached(ref scoreTextCache, ref scoreTextKey, (long)MathF.Round(displayScore),
                () => ((int)MathF.Round(displayScore)).ToString("D8"));
            Ui.TextRight(scoreText, right, 18, 64, Theme.Text);
            Ui.TextRight(accuracyText, right, 88, 32, Theme.TextDim);

            // Combo (bottom left) with a pop on every hit
            if (combo > 0 || comboBreakTimer > 0)
            {
                float pop = 1f + comboPop * 0.28f;
                string text = comboText;
                Color c = comboBreakTimer > 0 ? Theme.Miss : Theme.Text;
                var m = Ui.Measure(text, 84);
                Ui.TextPop(text, new Vector2(30 + m.X / 2, screenHeight - 58), 84, pop, 0, Faded(Theme.Accent, 0.35f * comboPop + 0.15f));
                Ui.TextPop(text, new Vector2(30 + m.X / 2, screenHeight - 58), 84, 1f + comboPop * 0.12f, 0, c);
            }

            // Judgement popup
            if (judgementTimer > 0)
            {
                float t = 1f - judgementTimer / JudgementDuration;
                float scale = Ease.OutBack(t * 4f) * (1f - t * 0.15f);
                float alpha = judgementTimer < 0.25f ? judgementTimer / 0.25f : 1f;
                var pos = new Vector2(hitZoneX + 10, trebleY - 80 - t * 26);
                Ui.TextPop(judgementText, pos, 44, scale, 0, Faded(Color.Black, alpha * 0.5f));
                Ui.TextPop(judgementText, pos - new Vector2(2, 2), 44, scale, 0, Faded(judgementColor, alpha));
            }

            // Low health vignette and combo milestone flash
            if (ratio < 0.3f && !isGameOver)
            {
                float v = (0.3f - ratio) / 0.3f * (0.6f + 0.4f * gameBeatPulse);
                Raylib.DrawRectangleGradientH(0, 0, 220, screenHeight, Faded(Theme.Miss, 0.45f * v), new Color(0, 0, 0, 0));
                Raylib.DrawRectangleGradientH(screenWidth - 220, 0, 220, screenHeight, new Color(0, 0, 0, 0), Faded(Theme.Miss, 0.45f * v));
            }
            if (edgeFlash > 0)
            {
                Raylib.DrawRectangleGradientV(0, 0, screenWidth, 160, Faded(Theme.Accent, 0.5f * edgeFlash), new Color(0, 0, 0, 0));
                Raylib.DrawRectangleGradientV(0, screenHeight - 160, screenWidth, 160, new Color(0, 0, 0, 0), Faded(Theme.Accent, 0.5f * edgeFlash));
            }

            if (level.Warnings.Count > 0 && editorOpen)
                Ui.Text("! " + level.Warnings[0], 30, 120, 22, Theme.Okay, Ui.Body);

            // Midi hint

            if (!MidiInput.HasDevice && showControlsHint && !editor.IsOpen)
            {
                int oct = LaptopOctaveOffset();
                string hint = oct > 0
                    ? "Laptop Keys [+1 OCT]:  [Q-P] C5-E6   |   [2-0] Black   |   [Z-M] C4-B4   |   [S-L] Black"
                    : oct < 0
                    ? "Laptop Keys [-1 OCT]:  [Q-P] C3-E4   |   [2-0] Black   |   [Z-M] C2-B2   |   [S-L] Black"
#if DEV_TOOLS
                    : "Laptop Keys:  [Q-P / 2-0] C4-E5   |   [Z-M / S-L] C3-B3   |   [Hold L/R Shift] -/+ Oct   |   [Space] Nearest";
#else
                    : "Laptop Keys:  [Q-P / 2-0] C4-E5   |   [Z-M / S-L] C3-B3   |   [Hold L/R Shift] -/+ Oct   |   [Esc] Pause";
#endif
                var m = Ui.Measure(hint, 20, Ui.Body);
                float pw = m.X + 32f, ph = 34f;
                float px = (screenWidth - pw) / 2f;
                float py = screenHeight - 44f;

                Raylib.DrawRectangleRounded(new Rectangle(px, py, pw, ph), 0.45f, 8, new Color(12, 14, 24, 210));
                Raylib.DrawRectangleRoundedLinesEx(new Rectangle(px, py, pw, ph), 0.45f, 8, 1.5f,
                    Theme.WithAlpha(oct != 0 ? Theme.Gold : Theme.Accent, 0.75f));
                Ui.TextCentered(hint, screenWidth / 2f, py + 7f, 20, oct != 0 ? Theme.Gold : Theme.TextDim, Ui.Body);
            }
            var activeFs = ActiveFreestyleAt(levelTimer);
            if (activeFs != null)
            {
                float pct = Math.Clamp(activeFs.EarnedPoints / (float)Math.Max(1, activeFs.TargetPoints), 0f, 1f);
                float mw = 360f, mh = 22f;
                float mx = screenWidth / 2f - mw / 2f, my = 24f;
                Raylib.DrawRectangleRounded(new Rectangle(mx, my, mw, mh), 1f, 8, new Color(0, 0, 0, 170));
                Raylib.DrawRectangleRounded(new Rectangle(mx, my, mw * pct, mh), 1f, 8, activeFs.Completed ? Theme.Gold : Theme.Perfect);
                Raylib.DrawRectangleRoundedLinesEx(new Rectangle(mx, my, mw, mh), 1f, 8, 2, new Color(255, 255, 255, 160));
                // Inline cache (no lambda: capturing activeFs would allocate a closure every frame)
                long fsKey = ((long)activeFs.EarnedPoints << 1) | (activeFs.Completed ? 1L : 0L) | ((long)activeFs.TargetPoints << 32);
                if (freestyleTagTextCache == null || freestyleTagTextKey != fsKey)
                {
                    freestyleTagTextCache = activeFs.Completed
                        ? $"FREESTYLE CLEAR ({activeFs.EarnedPoints}/{activeFs.TargetPoints})"
                        : $"FREESTYLE  {activeFs.EarnedPoints}/{activeFs.TargetPoints}";
                    freestyleTagTextKey = fsKey;
                }
                string tag = freestyleTagTextCache;
                Ui.TextCentered(tag, screenWidth / 2f, my + mh + 6f, 20, activeFs.Completed ? Theme.Gold : Theme.Perfect, Ui.Body);
            }
            if (freestyleBannerTimer > 0 && !string.IsNullOrEmpty(freestyleBannerText))
            {
                float alpha = Math.Clamp(freestyleBannerTimer / 0.35f, 0f, 1f);
                float pop = 1f + MathF.Sin((1f - alpha) * MathF.PI) * 0.15f;
                var bannerPos = new Vector2(screenWidth / 2f, activeFs != null ? 84f : 44f);
                Ui.TextPop(freestyleBannerText, bannerPos, 36, pop, 0, Faded(Theme.Gold, alpha));
            }
        }

        static void DrawCountdown()
        {
            if (levelTimer >= 0 && levelTimer > chart.BeatTimes.ElementAtOrDefault(1)) return;
            double beat = chart.BeatPosition(levelTimer);
            if (beat < -chart.TimeSigNum || beat >= 1) return;

            string text;
            float since;
            if (beat < 0)
            {
                double k = -beat;
                int n = (int)Math.Ceiling(k);
                since = (float)(n - k);
                text = n.ToString();
            }
            else { text = "GO!"; since = (float)beat; }

            float scale = Ease.OutBack(since * 4f) * (1.15f - since * 0.15f);
            float alpha = 1f - since * 0.85f;
            var centre = new Vector2((hitZoneX + screenWidth) / 2f, centerStaffY - 190);
            Ui.TextPop(text, centre, 150, scale, 0, Faded(Theme.Accent, alpha * 0.4f));
            Ui.TextPop(text, centre, 140, scale, 0, Faded(Theme.Text, alpha));
        }

        static readonly string[] SharpOrderNames = { "F#", "C#", "G#", "D#", "A#", "E#", "B#" };
        static readonly string[] FlatOrderNames  = { "Bb", "Eb", "Ab", "Db", "Gb", "Cb", "Fb" };

        /// <summary>
        /// Highlights clef landmarks (G, Middle C, Bass F) followed by key signature lines (e.g. Bb, Eb, Ab)
        /// during the pre-level count-in.
        /// </summary>
        static void DrawIntroGuides()
        {
            double beat = chart.BeatPosition(levelTimer);
            double startBeat = -2.0 * chart.TimeSigNum + 0.4; // Just after the transition wipe opens
            if (beat < startBeat || beat >= 0.85) return;

            bool hasKeySig = chart.KeySignature != 0;
            // Split the countdown at beat -2.0 if we need to show a key signature; otherwise keep landmarks up until GO!
            double splitBeat = hasKeySig ? -chart.TimeSigNum : 0.85;

            float pulse = 0.75f + 0.25f * gameBeatPulse;

            // Helper to draw a glowing staff line + pill label
            void DrawGuideLine(float startX, float endX, float badgeX, float y, string label, Color col, float alpha, float? clefRingX = null)
            {
                if (alpha <= 0.01f) return;

                // Soft outer glow + crisp inner line
                Raylib.DrawLineEx(new Vector2(startX, y), new Vector2(endX, y), 10f, Faded(col, alpha * 0.22f * pulse));
                Raylib.DrawLineEx(new Vector2(startX, y), new Vector2(endX, y), 3.5f, Faded(col, alpha * 0.85f));

                // Optional halo on the clef or key-signature symbol itself
                if (clefRingX.HasValue)
                {
                    float r = 16f + gameBeatPulse * 5f;
                    Raylib.DrawCircleV(new Vector2(clefRingX.Value, y), r, Faded(col, alpha * 0.28f));
                    Raylib.DrawRing(new Vector2(clefRingX.Value, y), r - 2.5f, r, 0, 360, 32, Faded(Color.White, alpha * 0.8f));
                }

                // Pill label on the line
                var textSize = Ui.Measure(label, 24, Ui.Body);
                float pw = Math.Max(44f, textSize.X + 22f), ph = 30f;
                var pill = new Rectangle(badgeX - pw / 2f, y - ph / 2f, pw, ph);
                Color ink = new(18, 18, 32, 255);

                Raylib.DrawRectangleRounded(Grow(pill, 2.5f), 1f, 10, Faded(ink, alpha));
                Raylib.DrawRectangleRounded(pill, 1f, 10, Faded(col, alpha));
                Ui.TextCentered(label, badgeX, y - textSize.Y / 2f, 24, Faded(ink, alpha), Ui.Body);
            }

            // =================================================================
            //  PHASE 1: CLEF LANDMARKS (G, Middle C, Bass F)
            // =================================================================
            if (beat < splitBeat)
            {
                float fadeIn = Math.Clamp((float)((beat - startBeat) / 0.6), 0f, 1f);
                float fadeOut = Math.Clamp((float)((splitBeat - beat) / 0.5), 0f, 1f);
                float alpha = Math.Min(fadeIn, fadeOut);

                float endX = hitZoneX + 460f;

                // 1. Treble G (2nd line from bottom = step 6, center of the treble clef swirl)
                float gY = trebleY + 6 * StepSpacing;
                DrawGuideLine(50f, endX, hitZoneX + 90f, gY, "G", TrebleZoneTint, alpha, 50f);

                // 2. Middle C (step 10 on treble / -2 on bass, with a wider ledger line)
                float cY = StaffY(10, -2);
                Raylib.DrawLineEx(new Vector2(hitZoneX - 45f, cY), new Vector2(hitZoneX + 45f, cY), 4f, Faded(Theme.Gold, alpha));
                DrawGuideLine(50f, endX, hitZoneX + 210f, cY, "Middle C", Theme.Gold, alpha);

                // 3. Bass F (2nd line from top = step 2, between the two bass clef dots)
                if (bassClefTransition > 0.01f)
                {
                    float fY = bassY + 2 * StepSpacing;
                    DrawGuideLine(50f, endX, hitZoneX + 340f, fY, "F", BassZoneTint, alpha * bassClefTransition, 50f);
                }
            }
            // =================================================================
            //  PHASE 2: KEY SIGNATURE LINES & LABELS (e.g. Bb, Eb, Ab)
            // =================================================================
            else if (hasKeySig)
            {
                float fadeIn = Math.Clamp((float)((beat - splitBeat) / 0.45), 0f, 1f);
                float fadeOut = Math.Clamp((float)((0.85 - beat) / 0.45), 0f, 1f);
                float alpha = Math.Min(fadeIn, fadeOut);

                int keySig = chart.KeySignature;
                int count = Math.Abs(keySig);
                Color keyCol = keySig > 0 ? TrebleZoneTint : Theme.Perfect;
                float endX = hitZoneX + 520f;

                for (int i = 0; i < count; i++)
                {
                    int step = keySig > 0 ? StaffMath.SharpSigSteps[i] : StaffMath.FlatSigSteps[i];
                    string name = keySig > 0 ? SharpOrderNames[i] : FlatOrderNames[i];
                    float accX = 140f + i * 16f;
                    // Stagger the pills horizontally so adjacent steps (like Bb and Ab) never overlap
                    float badgeX = hitZoneX + 75f + i * 68f;

                    // Treble stave key signature line
                    float ty = trebleY + step * StepSpacing;
                    DrawGuideLine(accX, endX, badgeX, ty, name, TrebleZoneTint, alpha, accX);

                    // If the accidental is on the top line/space (F5, E5, G5), also softly glow its lower octave on the stave
                    if (step <= 1 && step + 7 <= 8)
                    {
                        float lowTy = trebleY + (step + 7) * StepSpacing;
                        Raylib.DrawLineEx(new Vector2(accX, lowTy), new Vector2(endX, lowTy), 6f, Faded(TrebleZoneTint, alpha * 0.18f * pulse));
                        Raylib.DrawLineEx(new Vector2(accX, lowTy), new Vector2(endX, lowTy), 2.5f, Faded(TrebleZoneTint, alpha * 0.55f));
                    }

                    // Bass stave key signature line (only if bass clef is active)
                    if (bassClefTransition > 0.01f)
                    {
                        float bassAlpha = alpha * bassClefTransition;
                        float by = bassY + (step + 2) * StepSpacing;
                        DrawGuideLine(accX, endX, badgeX, by, name, BassZoneTint, bassAlpha, accX);
                    }
                }
            }
        }

        static void DrawOverlays(float frameDt)
        {
            if (!isPaused && !isGameOver) { overlayAlpha = 0; return; }
            overlayAlpha = Math.Min(1f, overlayAlpha + frameDt * (isGameOver ? 2f : 6f));
            Raylib.DrawRectangle(0, 0, screenWidth, screenHeight, new Color(5, 6, 14, (int)(190 * overlayAlpha)));
            int cx = screenWidth / 2, cy = screenHeight / 2;

            string title = isGameOver ? "GAME OVER" : "PAUSED";
            Color tc = isGameOver ? Theme.Miss : Theme.Text;
            Ui.TextPop(title, new Vector2(cx, cy - 230), 110, Ease.OutBack(overlayAlpha), 0, Faded(tc, overlayAlpha));
            if (overlayAlpha < 0.6f) return;

            int y = cy - 115;

            if (!isGameOver)
            {
                // Volume row (-10% / +10%)
                int volPct = (int)MathF.Round(masterVolume * 100f);
                Ui.Text($"VOLUME: {volPct}%", cx - 220, y + 14, 28, Theme.Text, Ui.Body);
                if (Ui.Button(new Rectangle(cx + 30, y, 80, 56), "-", masterVolume > 0.001f, 32, "pause_vol_down"))
                    masterVolume = Math.Clamp(masterVolume - 0.1f, 0f, 1f);
                if (Ui.Button(new Rectangle(cx + 140, y, 80, 56), "+", masterVolume < 0.999f, 32, "pause_vol_up"))
                    masterVolume = Math.Clamp(masterVolume + 0.1f, 0f, 1f);
                y += 72;

                if (isPracticeRun)
                {
                    string metroLabel = $"BACKING: {practiceBackingMode.ToString().ToUpper()}";
                    if (Ui.Button(new Rectangle(cx - 220, y, 440, 62), metroLabel, true, 26, "pause_metronome"))
                        practiceBackingMode = (PracticeBackingMode)(((int)practiceBackingMode + 1) % 3);
                    y += 82;
                }
                else
                {
                    // Audio sync row (-10ms / +10ms)
                    int syncMs = (int)MathF.Round(userSyncOffset * 1000f);
                    string syncLabel = syncMs > 0 ? $"+{syncMs} ms" : $"{syncMs} ms";
                    Ui.Text($"AUDIO SYNC: {syncLabel}", cx - 220, y + 14, 28, Theme.Text, Ui.Body);
                    if (Ui.Button(new Rectangle(cx + 30, y, 80, 56), "-", true, 32, "pause_sync_down"))
                    {
                        userSyncOffset = Math.Clamp(userSyncOffset - 0.01f, -0.5f, 0.5f);
                        ApplySyncOffset();
                    }
                    if (Ui.Button(new Rectangle(cx + 140, y, 80, 56), "+", true, 32, "pause_sync_up"))
                    {
                        userSyncOffset = Math.Clamp(userSyncOffset + 0.01f, -0.5f, 0.5f);
                        ApplySyncOffset();
                    }
                    y += 88;
                }

                // Note spacing row (-10% / +10%): distance per beat, saved between sessions
                {
                    int spPct = (int)MathF.Round(noteSpacing * 100f);
                    Ui.Text($"NOTE SPACING: {spPct}%", cx - 220, y + 14, 28, Theme.Text, Ui.Body);
                    if (Ui.Button(new Rectangle(cx + 30, y, 80, 56), "-", noteSpacing > MinNoteSpacing + 0.001f, 32, "pause_spacing_down"))
                    {
                        noteSpacing = Math.Clamp(MathF.Round((noteSpacing - 0.1f) * 10f) / 10f, MinNoteSpacing, MaxNoteSpacing);
                        SaveSettings();
                    }
                    if (Ui.Button(new Rectangle(cx + 140, y, 80, 56), "+", noteSpacing < MaxNoteSpacing - 0.001f, 32, "pause_spacing_up"))
                    {
                        noteSpacing = Math.Clamp(MathF.Round((noteSpacing + 0.1f) * 10f) / 10f, MinNoteSpacing, MaxNoteSpacing);
                        SaveSettings();
                    }
                    y += 72;
                }

                if (!MidiInput.HasDevice)
                {
                    string hintLabel = $"KEYBOARD HINT: {(showControlsHint ? "ON" : "OFF")}";
                    if (Ui.Button(new Rectangle(cx - 220, y, 440, 62), hintLabel, true, 26, "pause_ctrl_hint"))
                        showControlsHint = !showControlsHint;
                    y += 78;
                }

                if (Ui.Button(new Rectangle(cx - 220, y, 440, 72), "Continue")) isPaused = false;
                y += 92;
            }

            if (isPracticeRun)
            {
                if (Ui.Button(new Rectangle(cx - 220, y, 440, 72), "New Pattern"))
                    BeginTransition(() => StartPracticeDrill(activePracticeSkill, activePracticeBpm, activePracticeBars, practiceRandomKey));
                if (Ui.Button(new Rectangle(cx - 220, y + 92, 440, 72), "Back to Practice Room"))
                    BeginTransition(() => SetState(GameState.PracticeRoom));
            }
            else
            {
                if (Ui.Button(new Rectangle(cx - 220, y, 440, 72), "Retry") || (isGameOver && Raylib.IsKeyPressed(KeyboardKey.Enter)))
                    BeginTransition(() => StartLevel(currentMidiPath));
                if (Ui.Button(new Rectangle(cx - 220, y + 92, 440, 72), "Back to Map"))
                    BeginTransition(() => SetState(GameState.LevelList));

                if (isGameOver && lastRunRecommendedSkill.HasValue)
                {
                    var rec = lastRunRecommendedSkill.Value;
                    string recBtn = Ui.Fit($"Practice: {rec.Name} ({lastRunSuggestedBpm} BPM)", 420, 24);
                    if (Ui.Button(new Rectangle(cx - 220, y + 184, 440, 68), recBtn, true, 24, "go_practice_rec"))
                    {
                        practiceReturnStoryPath = currentMidiPath;
                        JumpToPracticeSkill(rec, lastRunSuggestedBpm);
                        BeginTransition(() => SetState(GameState.PracticeRoom));
                    }
                }
            }
        }
    }
}