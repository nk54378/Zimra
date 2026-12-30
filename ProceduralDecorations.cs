using System;
using System.Collections.Generic;
using System.Numerics;
using Raylib_cs;

namespace RhythmGameUI
{
    /// <summary>
    /// Generates static and live-animated procedural sprites into the game's texture cache
    /// so they appear in the Level Editor's Sprite tool alongside PNG assets.
    /// </summary>
    static class ProceduralDecorations
    {
        const int LogicalSize = 256;
        const int HighResSize = 1024;
        const int AnimBufferSize = 512;

        public static readonly List<string> Names = new();

        delegate void AnimatedDrawer(float time, float beatPulse, Color tint);
        static readonly Dictionary<uint, Texture2D> HighResStatic = new();
        static readonly Dictionary<uint, AnimatedDrawer> AnimatedDrawers = new();
        static float lastAnimTime, lastAnimPulse;

        public static bool IsAnimated(uint texId) => texId != 0 && AnimatedDrawers.ContainsKey(texId);

        /// <summary>Texture id of the "note_tag" sprite, which gameplay draws through <see cref="DrawNoteTag"/>.</summary>
        static uint noteTagTexId;
        public static bool IsNoteTag(uint texId) => texId != 0 && texId == noteTagTexId;

        /// <summary>Texture id of the "note_marker" sprite (plain triangle under a note), drawn through <see cref="DrawNoteMarker"/>.</summary>
        static uint noteMarkerTexId;
        public static bool IsNoteMarker(uint texId) => texId != 0 && texId == noteMarkerTexId;

        /// <summary>
        /// Refreshes high-res animated sprite buffers once per frame outside BeginTextureMode.
        /// Pass activeIds during gameplay to skip animated sprites not used in the current level.
        /// </summary>
        public static void UpdateAnimatedTextures(float time, float beatPulse, HashSet<uint>? activeIds = null)
        {
            lastAnimTime = time;
            lastAnimPulse = beatPulse;
        }

        /// <summary>
        /// Draws any static or animated procedural sprite using its 1024x1024 texture
        /// mapped cleanly to the 256px logical scale.
        /// </summary>
        public static bool TryDraw(uint texId, Vector2 pos, float scale, float rotationDeg, Color tint)
        {
            if (texId == 0) return false;

            if (AnimatedDrawers.TryGetValue(texId, out var draw))
            {
                Rlgl.PushMatrix();
                Rlgl.Translatef(pos.X, pos.Y, 0f);
                Rlgl.Rotatef(rotationDeg, 0f, 0f, 1f);
                Rlgl.Scalef(scale, scale, 1f);
                draw(lastAnimTime, lastAnimPulse, tint);
                Rlgl.PopMatrix();
                return true;
            }
            if (HighResStatic.TryGetValue(texId, out var hi) && hi.Id != 0)
            {
                float w = LogicalSize * scale, h = LogicalSize * scale;
                var dest = new Rectangle(pos.X, pos.Y, w, h);
                var origin = new Vector2(w / 2f, h / 2f);
                var src = new Rectangle(0, 0, hi.Width, hi.Height);
                Raylib.DrawTexturePro(hi, src, dest, origin, rotationDeg, tint);
                return true;
            }
            return false;
        }

        // Keeps existing LevelEditor.cs AssetGrid calls compiling cleanly
        public static bool TryDrawAnimated(uint texId, Vector2 pos, float scale, float rotationDeg, Color tint, float time, float beatPulse)
        {
            if (AnimatedDrawers.TryGetValue(texId, out var draw))
            {
                Rlgl.PushMatrix();
                Rlgl.Translatef(pos.X, pos.Y, 0f);
                Rlgl.Rotatef(rotationDeg, 0f, 0f, 1f);
                Rlgl.Scalef(scale, scale, 1f);
                draw(time, beatPulse, tint);
                Rlgl.PopMatrix();
                return true;
            }
            return TryDraw(texId, pos, scale, rotationDeg, tint);
        }

        public enum NoteTagState { Normal, Hit, Missed, Unknown }

        /// <summary>
        /// Draws the note tag for a note at <paramref name="notePos"/> (screen pixels). The tag is an equilateral
        /// triangle pointing at the notehead with the note's spelled name on it (letter and accidental), sized to
        /// fill as much of the triangle as fits.
        /// <paramref name="scale"/> is the decoration scale (1 = the 256px sprite grid used by other note overlays).
        /// </summary>
        public static void DrawNoteTag(Vector2 notePos, float scale, Color tint, int letter, int accidental,
                                       bool below, NoteTagState state)
            => DrawNoteTagCore(notePos, scale, tint, letter, accidental, below, 1f, state, lastAnimTime, lastAnimPulse, false);

        const float MarkerSide = 110f, MarkerHeight = 95.26f, MarkerGap = 44f;

        /// <summary>
        /// A small plain triangle pointing at a note (below it by default), with nothing written on it. It keeps the
        /// tag's colours (dark body, coloured border) and turns green with a pop when the note is hit.
        /// <paramref name="hitAge"/> is seconds since the hit (drives the pop and the colour blend).
        /// </summary>
        public static void DrawNoteMarker(Vector2 notePos, float scale, Color tint, bool below, NoteTagState state, float hitAge = 10f)
            => DrawNoteMarkerCore(notePos, scale, tint, below, state, hitAge, lastAnimTime, lastAnimPulse);

        static void DrawNoteMarkerCore(Vector2 note, float scale, Color tint, bool below, NoteTagState state, float hitAge, float t, float pulse)
        {
            float a = tint.A / 255f;
            if (a <= 0.01f) return;
            float dir = below ? 1f : -1f;
            bool plainTint = tint.R > 240 && tint.G > 240 && tint.B > 240;
            Color idle = plainTint ? Theme.Accent : new Color(tint.R, tint.G, tint.B, (byte)255);

            // Hit: blend to green over 0.12 s with a little overshoot in size; missed: dull red
            float hitK = state == NoteTagState.Hit ? Math.Clamp(hitAge / 0.12f, 0f, 1f) : 0f;
            Color accent = state == NoteTagState.Missed ? new Color(150, 70, 74, 255) : MixCol(idle, Theme.Good, hitK);
            if (state == NoteTagState.Missed) a *= 0.7f;
            float popAge = state == NoteTagState.Hit ? Math.Clamp(hitAge / 0.35f, 0f, 1f) : 1f;
            float pop = 1f + 0.06f * pulse + (state == NoteTagState.Hit ? 0.08f + 0.22f * (1f - popAge) * (1f - popAge) : 0f);

            float s = scale * pop;
            float bob = MathF.Sin(t * 3.1f) * 3f + pulse * 3f;
            Vector2 tip = note + new Vector2(0f, dir * (MarkerGap + bob) * scale);
            Vector2 baseMid = tip + new Vector2(0f, dir * MarkerHeight * s);
            Vector2 bl = baseMid - new Vector2(MarkerSide * 0.5f * s, 0f);
            Vector2 br = baseMid + new Vector2(MarkerSide * 0.5f * s, 0f);
            Vector2 c0 = (tip + bl + br) / 3f;
            var path = TagPath(tip, bl, br, baseMid, 0f);

            FillFan(path, c0, 1.18f + 0.06f * pulse, Fade(accent, a * (0.10f + 0.10f * pulse + 0.25f * hitK)));
            Color body = state == NoteTagState.Hit ? MixCol(new Color(30, 30, 45, 255), Theme.Good, 0.55f * hitK) : new Color(30, 30, 45, 255);
            FillFan(path, c0, 1f, Fade(body, a * 0.92f));
            DrawPolyline(Pts3(tip, bl, br), 7f * s, true, Fade(accent, a));
            DrawPolyline(Pts3(c0 + (tip - c0) * 0.72f, c0 + (bl - c0) * 0.72f, c0 + (br - c0) * 0.72f), 2f * s, true, Fade(Color.White, a * 0.14f));

            // One ring flashes out from the marker when the note is hit
            if (state == NoteTagState.Hit && popAge < 1f)
            {
                float r = (40f + 70f * popAge) * scale;
                Raylib.DrawRing(c0, r - 4f * scale, r, 0, 360, 36, Fade(Theme.Good, a * 0.6f * (1f - popAge)));
            }
        }

        /// <summary>
        /// Bright core for animated sprites (spark heads, centres, hot lines): the sprite's own colour, lifted a little
        /// toward white so it still glows. These used to be pure white, which showed as white spots on coloured sprites.
        /// </summary>
        static Color Core(Color col) => MixCol(new Color(col.R, col.G, col.B, (byte)255), Color.White, 0.22f);

        static Color MixCol(Color x, Color y, float k) =>
            new((int)(x.R + (y.R - x.R) * k), (int)(x.G + (y.G - x.G) * k), (int)(x.B + (y.B - x.B) * k), (int)(x.A + (y.A - x.A) * k));

        /// <summary>Screen-space bounds of a marker drawn by <see cref="DrawNoteMarker"/>, for editor picking.</summary>
        public static Rectangle NoteMarkerBounds(Vector2 notePos, float scale, bool below)
        {
            float dir = below ? 1f : -1f;
            float tipY = notePos.Y + dir * MarkerGap * scale, baseY = tipY + dir * MarkerHeight * scale;
            return new Rectangle(notePos.X - MarkerSide * 0.5f * scale, Math.Min(tipY, baseY), MarkerSide * scale, Math.Abs(baseY - tipY));
        }

        /// <summary>
        /// The low-note guide's version of the tag: a small, translucent cyan triangle hanging under a ledger note
        /// and pointing up at it. Same shape and motion as the note tag, but none of its menu colours.
        /// </summary>
        public static void DrawLowNoteHint(Vector2 notePos, int letter, int accidental, float alpha)
            => DrawOctaveHint(notePos, letter, accidental, alpha, 1f, false);

        /// <summary>
        /// Octave-guide triangle: under a low note pointing up, or over a high note pointing down.
        /// <paramref name="appear"/> (0..1) slides it out from the note and grows it with a slight overshoot.
        /// </summary>
        public static void DrawOctaveHint(Vector2 notePos, int letter, int accidental, float alpha, float appear, bool high)
        {
            appear = Math.Clamp(appear, 0f, 1f);
            float dir = high ? -1f : 1f;
            float grow = 0.65f + 0.35f * EaseOutBack(appear);
            var pos = notePos + new Vector2(0f, dir * (8f - (1f - appear) * 14f));   // a little clearance from the ledger notehead
            DrawNoteTagCore(pos, LowHintScale * grow, new Color(255, 255, 255, (int)(Math.Clamp(alpha, 0f, 1f) * 255)),
                            letter, accidental, !high, 1f, NoteTagState.Normal, lastAnimTime, lastAnimPulse, true);
        }

        static float EaseOutBack(float x)
        {
            const float c1 = 1.70158f, c3 = c1 + 1f;
            return 1f + c3 * MathF.Pow(x - 1f, 3f) + c1 * MathF.Pow(x - 1f, 2f);
        }

        /// <summary>
        /// Border styles that hint at a chord's quality at a glance:
        ///  - Single edge: minor.          - Double edge: major (also 6 and add9).
        ///  - Rounded corners: has a 7th   (maj7 = double + rounded, m7 = single + rounded).
        ///  - Dominant 7: double edge, sharp outside, rounded inside.
        ///  - Dashed edge: diminished      (dim; dim7 and m7b5 are dashed + rounded).
        ///  - Double dashed edge: augmented.
        ///  - Open base (gap in the wide edge): no 3rd (sus2, sus4, power chord).
        /// </summary>
        [Flags]
        public enum TagEdge { Single = 0, Double = 1, Rounded = 2, Dashed = 4, Open = 8, InnerRounded = 16 }

        /// <summary>Splits a chord name like "Ebm7" into root letter (0 = C), accidental and quality suffix.</summary>
        public static bool ParseChordName(string name, out int letter, out int accidental, out string suffix)
        {
            letter = 0; accidental = 0; suffix = "";
            if (string.IsNullOrEmpty(name)) return false;
            letter = "CDEFGAB".IndexOf(name[0]);
            if (letter < 0) return false;
            int i = 1;
            if (name.Length > 1 && (name[1] == '#' || name[1] == 'b')) { accidental = name[1] == '#' ? 1 : -1; i = 2; }
            suffix = name[i..];
            return true;
        }

        public static TagEdge EdgeForChordSuffix(string suffix) => suffix switch
        {
            "" or "6" or "add9" => TagEdge.Double,
            "m"                 => TagEdge.Single,
            "maj7"              => TagEdge.Double | TagEdge.Rounded,
            "m7"                => TagEdge.Rounded,
            "7"                 => TagEdge.Double | TagEdge.InnerRounded,
            "dim"               => TagEdge.Dashed,
            "dim7" or "m7b5"    => TagEdge.Dashed | TagEdge.Rounded,
            "aug"               => TagEdge.Double | TagEdge.Dashed,
            "sus2" or "sus4" or "5" => TagEdge.Open,
            _                   => TagEdge.Single,
        };

        /// <summary>
        /// Chord version of the note tag: a triangle pointing at the chord block with the root on it, the border
        /// style showing the chord quality (see <see cref="TagEdge"/>) and the quality written small beside it.
        /// <paramref name="anchor"/> is the point on the block's edge the triangle points at.
        /// </summary>
        public static void DrawChordTag(Vector2 anchor, float scale, Color tint, string chordName, bool below)
        {
            if (!ParseChordName(chordName, out int letter, out int acc, out string suffix)) return;
            DrawNoteTagCore(anchor, scale, tint, letter, acc, below, 1f, NoteTagState.Normal, lastAnimTime, lastAnimPulse,
                            false, EdgeForChordSuffix(suffix), suffix, ChordTagGap);
        }

        const float ChordTagGap = 16f;

        /// <summary>How far (pixels) a chord tag reaches from its anchor.</summary>
        public static float ChordTagReach(float scale) => (ChordTagGap + 164.5f + 12f) * scale;

        const float LowHintScale = 0.27f;
        static readonly Color LowHintCyan = new(80, 210, 255, 255);   // Theme.Perfect, the low-note guide colour

        /// <summary>Screen-space bounds of a tag drawn by <see cref="DrawNoteTag"/>, for editor picking.</summary>
        public static Rectangle NoteTagBounds(Vector2 notePos, float scale, bool below)
        {
            const float gap = 58f, side = 190f, height = 164.5f;
            float dir = below ? 1f : -1f;
            float tipY = notePos.Y + dir * gap * scale;
            float baseY = tipY + dir * height * scale;
            float top = Math.Min(tipY, baseY), bottom = Math.Max(tipY, baseY);
            return new Rectangle(notePos.X - side * 0.5f * scale, top, side * scale, bottom - top);
        }

        /// <summary>How far (pixels) the tag reaches from the notehead centre; used to flip it below very high notes.</summary>
        public static float NoteTagReach(float scale) => (58f + 164.5f + 12f) * scale;

        static void DrawDemoNotehead(Vector2 c, Color col)
        {
            Rlgl.PushMatrix();
            Rlgl.Translatef(c.X, c.Y, 0f);
            Rlgl.Rotatef(-22f, 0f, 0f, 1f);
            Rlgl.Scalef(1.32f, 1f, 1f);
            Raylib.DrawCircleV(Vector2.Zero, 30f, Fade(col, 0.9f));
            Rlgl.PopMatrix();
        }

        static void FillTri(Vector2 a, Vector2 b, Vector2 c, Color col)
        {
            // raylib culls back faces, so make the winding match the other fills in this file (positive cross)
            float cross = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            if (cross < 0f) (b, c) = (c, b);
            Raylib.DrawTriangle(a, b, c, col);
        }

        static void DrawNoteTagCore(Vector2 note, float scale, Color tint, int letter, int acc, bool below,
                                    float alphaMul, NoteTagState state, float t, float pulse, bool lowHint,
                                    TagEdge edge = TagEdge.Single, string? suffix = null, float gap = 58f)
        {
            // Geometry in sprite units (x scale): equilateral, side 190, tip `gap` (58) units from the notehead centre.
            // At the usual note-overlay scale (~0.4) that is a ~76 px triangle with a ~36 px letter.
            const float side = 190f, height = 164.5f;
            float dir = below ? 1f : -1f;                       // -1: tag above the note pointing down
            float a = (tint.A / 255f) * alphaMul;
            if (a <= 0.01f) return;

            bool plainTint = tint.R > 240 && tint.G > 240 && tint.B > 240;
            Color accent = state switch
            {
                NoteTagState.Hit => Theme.Good,
                NoteTagState.Missed => new Color(150, 70, 74, 255),
                _ when lowHint => LowHintCyan,
                _ => plainTint ? Theme.Accent : new Color(tint.R, tint.G, tint.B, (byte)255),
            };
            if (state == NoteTagState.Missed) a *= 0.7f;

            // Motion: a slow bob toward/away from the note, a kick on every beat, and a 1.5 degree sway
            float bob = MathF.Sin(t * 3.1f) * 5f + pulse * 4f;
            float pop = 1f + 0.07f * pulse + (state == NoteTagState.Hit ? 0.10f : 0f);
            float s = scale * pop;
            float sway = MathF.Sin(t * 1.7f) * 0.026f;
            Vector2 tip = note + new Vector2(0f, dir * (gap + bob) * scale);
            Vector2 baseMid = tip + new Vector2(0f, dir * height * s);
            Vector2 axis = new(MathF.Sin(sway), MathF.Cos(sway));       // swing the base around the tip
            Vector2 perp = new(axis.Y, -axis.X);
            baseMid = tip + axis * dir * height * s;
            Vector2 bl = baseMid - perp * side * 0.5f * s;
            Vector2 br = baseMid + perp * side * 0.5f * s;

            Vector2 c0 = (tip + bl + br) / 3f;
            bool rounded = (edge & TagEdge.Rounded) != 0;
            float cornerR = rounded ? 30f * s : 0f;
            var outline = TagPath(tip, bl, br, baseMid, cornerR);

            // Soft glow: two enlarged copies behind, breathing with the beat
            for (int g = 2; g >= 1; g--)
            {
                float grow = 1f + g * (0.10f + 0.05f * pulse);
                FillFan(outline, c0, grow, Fade(accent, a * (0.10f + 0.10f * pulse) / g));
            }

            // Body: dark blue-grey fill with the accent border (menu colour scheme). The low-note hint is a
            // see-through cyan pane instead, like the guide's ghost notehead.
            if (lowHint)
            {
                FillFan(outline, c0, 1f, Fade(accent, a * 0.22f));
                DrawPolyline(Pts3(tip, bl, br), 8f * s, true, Fade(accent, a * 0.75f));
            }
            else
            {
                FillFan(outline, c0, 1f, new Color(30, 30, 45, (int)(235 * a)));
                bool dbl = (edge & TagEdge.Double) != 0;
                // Double edges are two thinner strokes so the pair reads as clearly as one thick line
                StrokeTagPath(outline, (dbl ? 6.5f : 9f) * s, edge, 190f * s, Fade(accent, a));
                if (dbl)
                {
                    const float k = 0.78f;   // inner edge, pulled in toward the centre
                    bool innerRound = rounded || (edge & TagEdge.InnerRounded) != 0;
                    var inner = TagPath(c0 + (tip - c0) * k, c0 + (bl - c0) * k, c0 + (br - c0) * k, c0 + (baseMid - c0) * k,
                                        innerRound ? (rounded ? 20f : 24f) * s : 0f);
                    StrokeTagPath(inner, 5f * s, edge, 190f * s * k, Fade(accent, a * 0.95f));
                }
            }
            // Inner hairline gives the bevelled look (skipped where a double edge already sits)
            if ((edge & TagEdge.Double) == 0)
                DrawPolyline(TagPath(c0 + (tip - c0) * 0.80f, c0 + (bl - c0) * 0.80f, c0 + (br - c0) * 0.80f,
                                     c0 + (baseMid - c0) * 0.80f, cornerR * 0.6f).AsSpan(0, TagPathClosedCount), 2.5f * s, true,
                             Fade(Color.White, a * 0.14f));

            // A light runs round the border (about one lap every 2.2 s)
            Span<Vector2> corners = stackalloc Vector2[] { tip, br, bl };
            float u = Frac(t * 0.45f) * 3f;
            for (int k = 0; k < 6; k++)
            {
                float uu = u - k * 0.05f; if (uu < 0f) uu += 3f;
                int e = (int)uu % 3; float f = uu - MathF.Floor(uu);
                Vector2 p0 = Vector2.Lerp(corners[e], corners[(e + 1) % 3], f);
                Raylib.DrawCircleV(p0, (5.0f - k * 0.6f) * s, Fade(Color.White, a * (0.70f - k * 0.11f)));
            }

            // Twinkle at the tip on the beat
            float tw = (0.35f + 0.65f * pulse) * a;
            DrawStarFilled(tip + new Vector2(0f, dir * 2f * s), 4, (12f + 10f * pulse) * s, 3.2f * s, Fade(Color.White, tw));

            // Label: letter (display font) plus the accidental drawn as a notation glyph, scaled to the largest box
            // that fits inside the triangle's inner edge. The box sits on the base (the wide end) and its top corners
            // touch the slanted sides, so a lone letter grows taller than a letter with a sharp or flat.
            bool unknown = state == NoteTagState.Unknown;
            string L = unknown ? "?" : LetterStrings[Math.Clamp(letter, 0, 6)];
            bool hasAcc = acc != 0 && !unknown;
            const float refFs = 100f;
            var (font, capH, capMid) = TagFont();
            var refM = Ui.Measure(L, refFs, font);
            float inkH = refM.Y * capH;                                   // cap height as a fraction of the line box
            float accRefW = hasAcc ? refFs * 0.30f : 0f;
            float ratio = (refM.X * 1.04f + accRefW) / inkH;              // label width per unit of ink height
            const float inset = 12f;                                      // keep clear of the border
            float innerSide = (side - 2f * inset * 1.7320508f) * s;
            float innerH = innerSide * 0.8660254f;
            float boxH = innerSide / (ratio + 1.1547005f);                // w = r*h and w = innerSide*(1 - h/innerH)
            boxH = Math.Min(boxH, innerH * 0.66f);
            float fs = refFs * boxH / inkH;
            float fk = fs / refFs;
            Vector2 m = new(refM.X * fk, refM.Y * fk);
            float accW = accRefW * fk;
            float labelW = m.X * 1.04f + accW;

            // Box bottom on the inner base; the ink (not the line box) is centred in it
            float innerBaseY = baseMid.Y - dir * inset * s;
            float boxCy = innerBaseY - dir * (boxH * 0.5f + 2f * s);
            float lx = baseMid.X - labelW / 2f;
            float ly = boxCy - m.Y * capMid;                          // centre the caps, not the line box
            Color txt = lowHint ? Fade(new Color(225, 248, 255, 255), a * 0.95f) : Fade(Color.White, a);
            Ui.Text(L, lx + 0.03f * fs, ly + 0.035f * fs, fs, Fade(Color.Black, a * (lowHint ? 0.30f : 0.45f)), font);
            Ui.Text(L, lx, ly, fs, txt, font);
            if (hasAcc)
            {
                float gs = fs * 0.019f * (capH / 0.53f);                  // glyph scale: ~0.55 of the letter's height
                DrawAccidentalGlyph(new Vector2(lx + m.X * 1.04f + accW * 0.55f, boxCy - boxH * 0.16f), acc, gs, txt);
            }

            // Chord quality written small beside the triangle's wide end, in the tag colour
            if (!string.IsNullOrEmpty(suffix))
            {
                float sfs = fs * 0.62f;
                var sm = Ui.Measure(suffix, sfs, font);
                float sx = Math.Max(bl.X, br.X) + 4f * s;
                float sy = baseMid.Y - dir * 26f * s - sm.Y * capMid;
                Ui.Text(suffix, sx + 0.03f * sfs, sy + 0.035f * sfs, sfs, Fade(Color.Black, a * 0.5f), font);
                Ui.Text(suffix, sx, sy, sfs, Fade(new Color((int)(accent.R + (255 - accent.R) * 0.35f), (int)(accent.G + (255 - accent.G) * 0.35f), (int)(accent.B + (255 - accent.B) * 0.35f), 255), a), font);
            }
        }

        /// <summary>
        /// The tag label font: the secondary (body) font, with its measured cap height and cap centre as fractions
        /// of the raylib line box. Falls back to the display font's metrics if the body font didn't load.
        /// </summary>
        static (Font Font, float CapH, float CapMid) TagFont() =>
            Ui.Body.Texture.Id != Ui.Display.Texture.Id
                ? (Ui.Body, 0.629f, 0.502f)     // Lilita One: caps run 0.187-0.816 down the line box
                : (Ui.Display, 0.53f, 0.485f);  // Gantians: caps run 0.22-0.76

        // ---- Tag outline helpers ----
        static readonly List<Vector2> tagPathBuf = new(64);
        static int TagPathClosedCount;

        /// <summary>
        /// Outline of the tag as a polyline that starts and ends at the middle of the wide edge, going round
        /// bl, tip, br (each corner optionally rounded with radius r). The returned array's first
        /// <see cref="TagPathClosedCount"/> points form the closed loop; the last point repeats the start.
        /// </summary>
        static Vector2[] TagPath(Vector2 tip, Vector2 bl, Vector2 br, Vector2 baseMid, float r)
        {
            var pts = tagPathBuf;
            pts.Clear();
            pts.Add(baseMid);
            Span<Vector2> cs = stackalloc Vector2[] { bl, tip, br };
            for (int i = 0; i < 3; i++)
            {
                Vector2 p = cs[i], prev = i == 0 ? baseMid : cs[i - 1], next = i == 2 ? baseMid : cs[i + 1];
                if (r <= 0.5f) { pts.Add(p); continue; }
                Vector2 u1 = Vector2.Normalize(prev - p), u2 = Vector2.Normalize(next - p);
                float half = MathF.Acos(Math.Clamp(Vector2.Dot(u1, u2), -1f, 1f)) * 0.5f;
                float d = r / MathF.Tan(half);
                Vector2 centre = p + Vector2.Normalize(u1 + u2) * (r / MathF.Sin(half));
                Vector2 a0 = p + u1 * d - centre, a1 = p + u2 * d - centre;
                float ang0 = MathF.Atan2(a0.Y, a0.X), ang1 = MathF.Atan2(a1.Y, a1.X);
                float sweep = ang1 - ang0;
                while (sweep > MathF.PI) sweep -= MathF.Tau;
                while (sweep < -MathF.PI) sweep += MathF.Tau;
                const int segs = 8;
                for (int k = 0; k <= segs; k++)
                {
                    float an = ang0 + sweep * k / segs;
                    pts.Add(centre + new Vector2(MathF.Cos(an), MathF.Sin(an)) * r);
                }
            }
            TagPathClosedCount = pts.Count;
            pts.Add(baseMid);
            return pts.ToArray();
        }

        static void FillFan(Vector2[] path, Vector2 centre, float grow, Color col)
        {
            for (int i = 0; i + 1 < path.Length; i++)
                FillTri(centre, centre + (path[i] - centre) * grow, centre + (path[i + 1] - centre) * grow, col);
        }

        /// <summary>Strokes a tag outline: solid, dashed, or open (a gap in the middle of the wide edge).</summary>
        static void StrokeTagPath(Vector2[] path, float thick, TagEdge edge, float sideLen, Color col)
        {
            bool open = (edge & TagEdge.Open) != 0, dashed = (edge & TagEdge.Dashed) != 0;
            if (!open && !dashed)
            {
                // Closed loop without the duplicated start point (and without the base midpoint vertex)
                DrawPolyline(path.AsSpan(1, path.Length - 2), thick, true, col);
                return;
            }
            // Walk the path; the open gap removes 22% of the side either side of the base midpoint
            float total = 0f;
            for (int i = 0; i + 1 < path.Length; i++) total += Vector2.Distance(path[i], path[i + 1]);
            float trim = open ? sideLen * 0.22f : 0f;
            float dash = sideLen * 0.13f, space = sideLen * 0.07f;
            float pos = 0f;
            var run = new List<Vector2>(16);
            void Flush() { if (run.Count >= 2) DrawPolyline(run.ToArray(), thick, false, col); run.Clear(); }
            bool On(float d)
            {
                if (d < trim || d > total - trim) return false;
                if (!dashed) return true;
                float u = (d - trim) % (dash + space);
                return u < dash;
            }
            const float stepLen = 2f;
            for (int i = 0; i + 1 < path.Length; i++)
            {
                Vector2 p0 = path[i], p1 = path[i + 1];
                float len = Vector2.Distance(p0, p1);
                int n = Math.Max(1, (int)(len / stepLen));
                for (int k = 0; k < n; k++)
                {
                    float f = (float)k / n, d = pos + len * f;
                    if (On(d)) run.Add(Vector2.Lerp(p0, p1, f));
                    else Flush();
                }
                pos += len;
            }
            if (On(total - 0.01f)) run.Add(path[^1]);
            Flush();
        }

        static readonly string[] LetterStrings = { "C", "D", "E", "F", "G", "A", "B" };

        /// <summary>Small sharp / flat drawn with lines so it never depends on the font having the glyph.</summary>
        static void DrawAccidentalGlyph(Vector2 c, int acc, float s, Color col)
        {
            if (acc > 0)
            {
                float w = 7f * s, h = 22f * s, th = 3.2f * s;
                DrawSegment(c + new Vector2(-w * 0.45f, -h * 0.5f), c + new Vector2(-w * 0.45f, h * 0.55f), th, col);
                DrawSegment(c + new Vector2(w * 0.45f, -h * 0.6f), c + new Vector2(w * 0.45f, h * 0.45f), th, col);
                DrawSegment(c + new Vector2(-w * 1.05f, -h * 0.12f), c + new Vector2(w * 1.05f, -h * 0.26f), th * 1.35f, col);
                DrawSegment(c + new Vector2(-w * 1.05f, h * 0.22f), c + new Vector2(w * 1.05f, h * 0.08f), th * 1.35f, col);
            }
            else
            {
                float h = 24f * s, th = 3.2f * s;
                Vector2 top = c + new Vector2(-5f * s, -h * 0.62f), bot = c + new Vector2(-5f * s, h * 0.42f);
                DrawSegment(top, bot, th, col);
                Span<Vector2> bowl = stackalloc Vector2[7];
                for (int i = 0; i < 7; i++)
                {
                    float k = i / 6f;
                    float ang = -MathF.PI * 0.55f + k * MathF.PI * 1.05f;
                    bowl[i] = c + new Vector2(-5f * s + MathF.Cos(ang) * 8.5f * s + 1f * s, h * 0.16f + MathF.Sin(ang) * 7.5f * s);
                }
                bowl[0] = c + new Vector2(-5f * s, h * 0.06f);
                bowl[6] = bot;
                DrawPolyline(bowl, th, false, col);
            }
        }

        public static void Unload()
        {
            foreach (var tex in HighResStatic.Values)
                if (tex.Id != 0) Raylib.UnloadTexture(tex);
            HighResStatic.Clear();
            AnimatedDrawers.Clear();
        }

        public static void RegisterAll(Dictionary<string, Texture2D> cache)
        {
            Names.Clear();
            Unload();

            void Add(string name, Action<Vector2> draw)
            {
                Names.Add(name);
                if (cache.TryGetValue(name, out var existing) && existing.Id != 0) return;
                Texture2D thumb = BakeSprite(LogicalSize, draw, false);
                cache[name] = thumb;
                HighResStatic[thumb.Id] = BakeSprite(HighResSize, draw, true);
            }

            void AddAnimated(string name, AnimatedDrawer draw)
            {
                Names.Add(name);
                if (cache.TryGetValue(name, out var existing) && existing.Id != 0) return;
                Texture2D thumb = BakeAnimatedThumbnail(LogicalSize, draw);
                cache[name] = thumb;
                AnimatedDrawers[thumb.Id] = draw;
            }

            // ==================== STATIC ARROWS ====================
            Add("arrow_chevron", c =>
                DrawPolyline(stackalloc Vector2[] { c + new Vector2(-34, -78), c + new Vector2(46, 0), c + new Vector2(-34, 78) }, 24, false));

            Add("arrow_double", c =>
            {
                foreach (float dx in new[] { -40f, 28f })
                    DrawPolyline(Pts3( c + new Vector2(dx - 34, -72), c + new Vector2(dx + 38, 0), c + new Vector2(dx - 34, 72) ), 20, false);
            });

            Add("arrow_triple", c =>
            {
                foreach (float dx in new[] { -60f, 0f, 60f })
                    DrawPolyline(Pts3( c + new Vector2(dx - 26, -64), c + new Vector2(dx + 30, 0), c + new Vector2(dx - 26, 64) ), 16, false);
            });

            Add("arrow_outline", c =>
                DrawPolyline(stackalloc Vector2[]
                {
                    c + new Vector2(-92, -32), c + new Vector2(8, -32), c + new Vector2(8, -76),
                    c + new Vector2(96, 0),
                    c + new Vector2(8, 76), c + new Vector2(8, 32), c + new Vector2(-92, 32)
                }, 13, true));

            Add("arrow_thin", c =>
            {
                DrawSegment(c + new Vector2(-92, 0), c + new Vector2(84, 0), 12);
                DrawPolyline(stackalloc Vector2[] { c + new Vector2(30, -52), c + new Vector2(88, 0), c + new Vector2(30, 52) }, 12, false);
            });

            Add("arrow_curved", c =>
            {
                const float r = 72f;
                const float endDeg = 35f;
                DrawArc(c, r, -160f, endDeg, 16, 36);

                float rad = endDeg * (MathF.PI / 180f);
                Vector2 radial = new(MathF.Cos(rad), MathF.Sin(rad));
                Vector2 tangent = new(-MathF.Sin(rad), MathF.Cos(rad));
                Vector2 tipBase = c + radial * r;
                Raylib.DrawTriangle(
                    tipBase + tangent * 36f,
                    tipBase - tangent * 10f + radial * 28f,
                    tipBase - tangent * 10f - radial * 28f,
                    Color.White);
            });

            // ==================== STATIC STARS & SPARKLES ====================
            Add("star_4pt", c => DrawStarFilled(c, 4, 106, 22));
            Add("star_5pt", c => DrawStarFilled(c, 5, 104, 42));
            Add("star_5pt_hollow", c => DrawPolyline(StarPoints(c, 5, 102, 42), 11, true));
            Add("star_burst", c => DrawStarFilled(c, 8, 108, 28));

            // ==================== STATIC GEOMETRIC & RETICLES ====================
            Add("geo_diamond", c =>
            {
                DrawPolyline(PolygonPoints(c, 4, 100, -90f), 12, true);
                DrawPolyline(PolygonPoints(c, 4, 58, -90f), 6, true);
            });

            Add("geo_hex", c =>
            {
                DrawPolyline(PolygonPoints(c, 6, 98, -90f), 12, true);
                DrawPolyline(PolygonPoints(c, 6, 66, -90f), 5, true);
            });

            Add("geo_triangle", c => DrawPolyline(PolygonPoints(c, 3, 98, -90f), 13, true));

            Add("geo_ring", c =>
            {
                DrawArc(c, 92, 0, 360, 14, 64);
                DrawArc(c, 68, 0, 360, 4, 48);
            });

            Add("geo_ring_dashed", c =>
            {
                for (int i = 0; i < 8; i++)
                    DrawArc(c, 90, i * 45f + 6f, i * 45f + 34f, 12, 12);
                for (int i = 0; i < 4; i++)
                {
                    float a = i * 90f * (MathF.PI / 180f);
                    Vector2 d = new(MathF.Cos(a), MathF.Sin(a));
                    DrawSegment(c + d * 56f, c + d * 74f, 6);
                }
            });

            Add("geo_crosshair", c =>
            {
                DrawArc(c, 70, 0, 360, 8, 56);
                for (int i = 0; i < 4; i++)
                {
                    float a = i * 90f * (MathF.PI / 180f);
                    Vector2 d = new(MathF.Cos(a), MathF.Sin(a));
                    DrawSegment(c + d * 34f, c + d * 104f, 10);
                }
                Raylib.DrawCircleV(c, 10, Color.White);
            });

            // ==================== STATIC GLOWS & ACCENTS ====================
            Add("fx_glow", c =>
            {
                const int steps = 24;
                for (int i = 0; i < steps; i++)
                {
                    float t = i / (float)(steps - 1);
                    float r = 114f * (1f - t * 0.88f);
                    int alpha = (int)(10 + t * 18);
                    Raylib.DrawCircleV(c, r, new Color(255, 255, 255, alpha));
                }
                Raylib.DrawCircleV(c, 18f, new Color(255, 255, 255, 180));
            });

            Add("fx_beam", c =>
            {
                Raylib.DrawEllipse((int)c.X, (int)c.Y, 120, 44, new Color(255, 255, 255, 45));
                Raylib.DrawEllipse((int)c.X, (int)c.Y, 116, 24, new Color(255, 255, 255, 110));
                Raylib.DrawEllipse((int)c.X, (int)c.Y, 110, 12, new Color(255, 255, 255, 190));
                Raylib.DrawEllipse((int)c.X, (int)c.Y, 100, 6, Color.White);
            });

            Add("fx_lightning", c =>
            {
                Raylib.DrawTriangle(c + new Vector2(26, -104), c + new Vector2(-50, 10), c + new Vector2(14, 10), Color.White);
                Raylib.DrawTriangle(c + new Vector2(-14, -10), c + new Vector2(50, -10), c + new Vector2(-26, 104), Color.White);
            });

            Add("fx_warning", c =>
            {
                DrawPolyline(stackalloc Vector2[] { c + new Vector2(0, -88), c + new Vector2(96, 76), c + new Vector2(-96, 76) }, 14, true);
                DrawSegment(c + new Vector2(0, -28), c + new Vector2(0, 20), 16);
                Raylib.DrawCircleV(c + new Vector2(0, 48), 10, Color.White);
            });

            // ==================== ANIMATED SPRITES ====================
            // All animated drawers draw centered at (0, 0) in [-128..128] local space.

            AddAnimated("anim_chevrons", (t, pulse, col) =>
            {
                for (int i = 0; i < 3; i++)
                {
                    float phase = Frac(t * 1.4f + i / 3f);
                    float x = -72f + phase * 144f;
                    float a = MathF.Sin(phase * MathF.PI); // smooth fade in & out
                    float h = 58f + pulse * 10f;
                    DrawPolyline(Pts3( new Vector2(x - 24, -h), new Vector2(x + 26, 0), new Vector2(x - 24, h) ), 15f, false, Fade(col, a));
                }
            });

            AddAnimated("anim_pulse_rings", (t, pulse, col) =>
            {
                for (int i = 0; i < 3; i++)
                {
                    float phase = Frac(t * 0.85f + i / 3f);
                    float r = 14f + phase * 98f;
                    float thick = Math.Max(2f, (1f - phase) * 14f + pulse * 3f);
                    Raylib.DrawRing(Vector2.Zero, Math.Max(0.5f, r - thick), r, 0, 360, 40, Fade(col, (1f - phase) * 0.95f));
                }
            });

            AddAnimated("anim_equalizer", (t, pulse, col) =>
            {
                const int bars = 7;
                const float barW = 20f, gap = 10f;
                float startX = -((bars - 1) * (barW + gap)) / 2f;
                for (int i = 0; i < bars; i++)
                {
                    float wave = 0.5f + 0.5f * MathF.Sin(t * (5.5f + i * 0.9f) + i * 1.3f);
                    float centerBoost = 1f - MathF.Abs(i - 3f) * 0.12f;
                    float h = (26f + wave * 115f + pulse * 55f) * centerBoost;
                    float bx = startX + i * (barW + gap) - barW / 2f;
                    Raylib.DrawRectangleRounded(new Rectangle(bx, 88f - h, barW, h), 0.35f, 6, Fade(col, 0.88f));
                    Raylib.DrawRectangleRounded(new Rectangle(bx, 88f - h - 10f, barW, 6f), 0.5f, 4, Fade(Core(col), col.A / 255f * 0.8f));
                }
            });

            AddAnimated("anim_radar", (t, pulse, col) =>
            {
                float sweepDeg = (t * 150f) % 360f;
                Raylib.DrawCircleSector(Vector2.Zero, 90f, sweepDeg - 55f, sweepDeg, 20, Fade(col, 0.28f));
                DrawArc(Vector2.Zero, 92f, 0, 360, 6f, 48, Fade(col, 0.75f));
                DrawArc(Vector2.Zero, 52f, 0, 360, 3f, 36, Fade(col, 0.45f));

                float rad = sweepDeg * (MathF.PI / 180f);
                DrawSegment(Vector2.Zero, new Vector2(MathF.Cos(rad), MathF.Sin(rad)) * 92f, 5f, col);

                // 4 pulsing corner brackets
                float br = 76f + pulse * 14f;
                for (int i = 0; i < 4; i++)
                {
                    float a0 = i * 90f + 22f;
                    DrawArc(Vector2.Zero, br, a0, a0 + 46f, 8f, 10, col);
                }
                Raylib.DrawCircleV(Vector2.Zero, 8f + pulse * 4f, col);
            });

            AddAnimated("anim_sparkle", (t, pulse, col) =>
            {
                float s1 = 0.82f + 0.18f * MathF.Sin(t * 5f) + pulse * 0.16f;
                float s2 = 0.65f + 0.25f * MathF.Cos(t * 5f);
                DrawStarFilled(Vector2.Zero, 4, 108f * s1, 18f * s1, col);
                // Secondary diagonal glints
                var diag = StarPoints(Vector2.Zero, 4, 70f * s2, 10f * s2, -45f);
                for (int i = 0; i < diag.Length; i++)
                    Raylib.DrawTriangle(Vector2.Zero, diag[i], diag[(i + 1) % diag.Length], Fade(col, 0.65f));
                Raylib.DrawCircleV(Vector2.Zero, 16f + pulse * 6f, Fade(Core(col), col.A / 255f * 0.9f));
            });

            AddAnimated("anim_orbit", (t, pulse, col) =>
            {
                DrawEllipseRing(Vector2.Zero, 102f, 40f, 28f, 5f, Fade(col, 0.55f));
                DrawEllipseRing(Vector2.Zero, 102f, 40f, -28f, 5f, Fade(col, 0.55f));

                Vector2 p1 = EllipsePoint(102f, 40f, 28f, t * 3.4f);
                Vector2 p2 = EllipsePoint(102f, 40f, -28f, -t * 3.4f + 1.8f);
                Raylib.DrawCircleV(p1, 16f, Fade(col, 0.4f));
                Raylib.DrawCircleV(p1, 9f, col);
                Raylib.DrawCircleV(p2, 16f, Fade(col, 0.4f));
                Raylib.DrawCircleV(p2, 9f, col);

                Raylib.DrawCircleV(Vector2.Zero, 24f + pulse * 10f, Fade(col, 0.35f));
                Raylib.DrawCircleV(Vector2.Zero, 14f + pulse * 4f, col);
            });

            AddAnimated("anim_lightning_arc", (t, pulse, col) =>
            {
                int seed = (int)MathF.Floor(t * 14f); // snaps to a new bolt 14 times/sec
                const int segs = 10;
                Span<Vector2> pts = stackalloc Vector2[segs + 1];
                for (int i = 0; i <= segs; i++)
                {
                    float u = i / (float)segs;
                    float env = MathF.Sin(u * MathF.PI); // pinned at both ends
                    float jitter = (Hash01(seed, i) - 0.5f) * (74f + pulse * 36f) * env;
                    pts[i] = new Vector2(-108f + u * 216f, jitter);
                }
                DrawPolyline(pts, 18f, false, Fade(col, 0.28f));
                DrawPolyline(pts, 8f, false, col);
                DrawPolyline(pts, 3f, false, Fade(Core(col), col.A / 255f * 0.9f));
            });

            AddAnimated("anim_portal", (t, pulse, col) =>
            {
                float a1 = (t * 65f) % 360f;
                float a2 = (-t * 95f) % 360f;
                for (int i = 0; i < 6; i++)
                    DrawArc(Vector2.Zero, 96f, a1 + i * 60f + 8f, a1 + i * 60f + 46f, 10f, 10, col);
                DrawPolyline(PolygonPoints(Vector2.Zero, 6, 70f + pulse * 8f, a2), 7f, true, Fade(col, 0.85f));
                DrawPolyline(PolygonPoints(Vector2.Zero, 3, 46f, -a2), 5f, true, Fade(col, 0.7f));
                Raylib.DrawCircleV(Vector2.Zero, 16f + pulse * 8f, Fade(col, 0.5f));
            });

            AddAnimated("anim_wave", (t, pulse, col) =>
            {
                const int steps = 28;
                Span<Vector2> pts = stackalloc Vector2[steps + 1];
                float amp = 38f + pulse * 34f;
                for (int i = 0; i <= steps; i++)
                {
                    float u = i / (float)steps;
                    float env = MathF.Sin(u * MathF.PI);
                    float y = MathF.Sin(u * MathF.PI * 4f - t * 8f) * amp * env;
                    pts[i] = new Vector2(-110f + u * 220f, y);
                }
                DrawPolyline(pts, 18f, false, Fade(col, 0.25f));
                DrawPolyline(pts, 8f, false, col);
                DrawPolyline(pts, 3f, false, Fade(Core(col), col.A / 255f * 0.85f));
            });

            AddAnimated("anim_heartbeat", (t, pulse, col) =>
            {
                float mainR = 54f + pulse * 44f;
                float echoPhase = Frac(t * 1.5f);
                float echoR = 54f + echoPhase * 58f;
                DrawPolyline(PolygonPoints(Vector2.Zero, 4, echoR, -90f), 6f, true, Fade(col, (1f - echoPhase) * 0.7f));
                DrawPolyline(PolygonPoints(Vector2.Zero, 4, mainR, -90f), 11f, true, col);
                DrawPolyline(PolygonPoints(Vector2.Zero, 4, mainR * 0.55f, -90f), 6f, true, Fade(col, 0.75f));
            });
            // ==================== NOTE TAG (Zimra staple) ====================
            // Preview/thumbnail: a demo notehead with its tag. In a level the tag reads the note it sits on instead.
            AddAnimated("note_tag", (t, pulse, col) =>
            {
                var head = new Vector2(0f, 74f);
                DrawDemoNotehead(head, col);
                DrawNoteTagCore(head, 0.68f, col, 5, 1, false, 1f, NoteTagState.Normal, t, pulse, false);
            });

            // Plain marker triangle: preview shows a demo note with the marker under it, flicking to its hit colour
            AddAnimated("note_marker", (t, pulse, col) =>
            {
                var head = new Vector2(0f, -40f);
                DrawDemoNotehead(head, col);
                float cyc = Frac(t * 0.4f);
                DrawNoteMarkerCore(head, 0.9f, col, true, cyc > 0.55f ? NoteTagState.Hit : NoteTagState.Normal, (cyc - 0.55f) * 2.5f, t, pulse);
            });

            // ==================== NOTE OVERLAYS (STATIC) ====================
            Add("note_halo", c =>
            {
                // Soft glowing aura ring with a hollow center for the notehead
                for (int i = 0; i < 10; i++)
                {
                    float t = i / 9f;
                    float r = 46f + t * 44f;
                    int alpha = (int)((1f - t) * 48f);
                    Raylib.DrawRing(c, r - 10f, r, 0, 360, 48, new Color(255, 255, 255, alpha));
                }
                Raylib.DrawRing(c, 44f, 50f, 0, 360, 48, new Color(255, 255, 255, 220));
            });

            Add("note_brackets", c =>
            {
                // Four sleek corner brackets framing the notehead
                const float d = 54f, arm = 24f;
                for (int sx = -1; sx <= 1; sx += 2)
                for (int sy = -1; sy <= 1; sy += 2)
                {
                    Vector2 corner = c + new Vector2(sx * d, sy * d);
                    DrawPolyline(Pts3(
                        corner + new Vector2(-sx * arm, 0),
                        corner,
                        corner + new Vector2(0, -sy * arm)
                    ), 9f, false);
                }
            });

            Add("note_wings", c =>
            {
                // Three-feather stylized wings extending out from the left and right of the note
                for (int side = -1; side <= 1; side += 2)
                {
                    DrawPolyline(Pts3( c + new Vector2(side * 44, -6), c + new Vector2(side * 86, -42), c + new Vector2(side * 116, -24) ), 11f, false);
                    DrawPolyline(Pts3( c + new Vector2(side * 48, 8),  c + new Vector2(side * 82, -10), c + new Vector2(side * 106, 6) ),   9f, false);
                    DrawPolyline(Pts3( c + new Vector2(side * 44, 22), c + new Vector2(side * 74, 16),  c + new Vector2(side * 90, 32) ),   7f, false);
                }
            });

            Add("note_crown", c =>
            {
                // Compact 3-point crown perched cleanly above the notehead
                DrawPolyline(stackalloc Vector2[]
                {
                    c + new Vector2(-46, -54),
                    c + new Vector2(-54, -92),
                    c + new Vector2(-22, -72),
                    c + new Vector2(0,   -104),
                    c + new Vector2(22,  -72),
                    c + new Vector2(54,  -92),
                    c + new Vector2(46,  -54),
                }, 9f, true);
                Raylib.DrawCircleV(c + new Vector2(0, -108), 6f, Color.White);
            });

            Add("note_rays", c =>
            {
                // 8 comic/anime emphasis spikes radiating from around the note
                for (int i = 0; i < 8; i++)
                {
                    float a = (i * 45f + 22.5f) * (MathF.PI / 180f);
                    Vector2 dir = new(MathF.Cos(a), MathF.Sin(a));
                    float inner = (i % 2 == 0) ? 54f : 62f;
                    float outer = (i % 2 == 0) ? 108f : 92f;
                    DrawSegment(c + dir * inner, c + dir * outer, i % 2 == 0 ? 9f : 6f);
                }
            });

            // ==================== NOTE OVERLAYS (ANIMATED) ====================
            AddAnimated("note_anim_lock", (t, pulse, col) =>
            {
                // Rotating tactical reticle that snaps inward toward the note on every beat
                float rot = t * 0.6f;
                float dist = 66f - pulse * 14f;
                for (int i = 0; i < 4; i++)
                {
                    float a = rot + i * MathF.PI / 2f;
                    Vector2 dir = new(MathF.Cos(a), MathF.Sin(a));
                    Vector2 perp = new(-dir.Y, dir.X);
                    Vector2 tip = dir * dist;
                    DrawPolyline(Pts3( tip - dir * 18f - perp * 16f, tip, tip - dir * 18f + perp * 16f ), 7f, false, col);
                }
                Raylib.DrawRing(Vector2.Zero, 46f, 49f, 0, 360, 36, Fade(col, 0.35f + pulse * 0.4f));
            });

            AddAnimated("note_anim_orbit", (t, pulse, col) =>
            {
                // 3 glowing sparks circling the notehead with fading motion trails
                const float r = 64f;
                Raylib.DrawRing(Vector2.Zero, r - 2f, r + 2f, 0, 360, 40, Fade(col, 0.2f));
                for (int i = 0; i < 3; i++)
                {
                    float baseAng = t * 3.8f + i * (MathF.Tau / 3f);
                    for (int k = 5; k >= 0; k--)
                    {
                        float a = baseAng - k * 0.14f;
                        float fade = 1f - k / 6f;
                        Vector2 p = new(MathF.Cos(a) * r, MathF.Sin(a) * r);
                        Raylib.DrawCircleV(p, (5f + pulse * 3f) * fade, Fade(col, fade * 0.9f));
                    }
                    Vector2 head = new(MathF.Cos(baseAng) * r, MathF.Sin(baseAng) * r);
                    Raylib.DrawCircleV(head, 4f, Fade(Core(col), col.A / 255f * 0.9f));
                }
            });

            AddAnimated("note_anim_flame", (t, pulse, col) =>
            {
                // Rising ember wisps licking upward off the sides of the notehead
                Raylib.DrawRing(Vector2.Zero, 44f, 52f + pulse * 6f, 0, 360, 36, Fade(col, 0.35f));
                for (int i = 0; i < 8; i++)
                {
                    float phase = Frac(t * 1.25f + i / 8f);
                    float spreadX = (Hash01(i + 10, 1) - 0.5f) * 96f;
                    float sway = MathF.Sin(t * 7f + i * 2.1f) * 10f * phase;
                    float y = 26f - phase * 130f;
                    float r = (16f + pulse * 5f) * (1f - phase * 0.85f);
                    float a = MathF.Sin(phase * MathF.PI) * 0.85f;
                    Raylib.DrawCircleV(new Vector2(spreadX + sway, y), r, Fade(col, a));
                    Raylib.DrawCircleV(new Vector2(spreadX + sway, y), r * 0.45f, Fade(Core(col), col.A / 255f * a * 0.7f));
                }
            });

            AddAnimated("note_anim_shimmer", (t, pulse, col) =>
            {
                // 4 twinkling 4-point glints pulsing out of phase around the note
                for (int i = 0; i < 4; i++)
                {
                    float a = (45f + i * 90f) * (MathF.PI / 180f);
                    float twinkle = 0.25f + 0.75f * MathF.Pow(0.5f + 0.5f * MathF.Sin(t * 4.5f + i * 1.57f), 2f);
                    float scale = (18f + pulse * 8f) * twinkle;
                    Vector2 p = new(MathF.Cos(a) * 66f, MathF.Sin(a) * 66f);
                    DrawStarFilled(p, 4, scale, scale * 0.22f, Fade(col, twinkle));
                    Raylib.DrawCircleV(p, scale * 0.2f, Fade(Core(col), col.A / 255f * twinkle));
                }
            });

            AddAnimated("note_anim_ripple", (t, pulse, col) =>
            {
                // Tight shockwaves radiating cleanly from the rim of the notehead
                for (int i = 0; i < 2; i++)
                {
                    float phase = Frac(t * 1.1f + i * 0.5f);
                    float r = 42f + phase * 72f;
                    float thick = Math.Max(2f, (1f - phase) * 10f + pulse * 3f);
                    Raylib.DrawRing(Vector2.Zero, r - thick, r, 0, 360, 40, Fade(col, (1f - phase) * 0.9f));
                }
            });
            AddAnimated("note_anim_crescent", (t, pulse, col) =>
            {
                float spinDeg = (t * 90f) % 360f;   // 90 degrees per second
                float r = 64f + pulse * 10f;        // pops outward 10px on each beat
                const int slices = 12;
                for (int i = 0; i < slices; i++)
                {
                    float u0 = i / (float)slices;
                    float u1 = (i + 1) / (float)slices;
                    float thickness = MathF.Sin((u0 + u1) * 0.5f * MathF.PI) * 16f + 2f;
                    float a0 = spinDeg + u0 * 210f;
                    float a1 = spinDeg + u1 * 210f;
                    Raylib.DrawRing(Vector2.Zero, r - thickness, r, a0, a1, 4, col);
                }
                
                float starRad = (spinDeg + 285f) * (MathF.PI / 180f);
                Vector2 starPos = new(MathF.Cos(starRad) * r, MathF.Sin(starRad) * r);
                DrawStarFilled(starPos, 4, 14f + pulse * 6f, 4f, Fade(Core(col), col.A / 255f));
            });

            noteTagTexId = cache.TryGetValue("note_tag", out var tagTex) ? tagTex.Id : 0;
            noteMarkerTexId = cache.TryGetValue("note_marker", out var markTex) ? markTex.Id : 0;
        }

        // ---------------- Baking & geometry helpers ----------------
        static Texture2D BakeSprite(int pixelSize, Action<Vector2> draw, bool mipmaps)
        {
            var rt = Raylib.LoadRenderTexture(pixelSize, pixelSize);
            float factor = pixelSize / (float)LogicalSize;
            Raylib.BeginTextureMode(rt);
            Raylib.ClearBackground(new Color(255, 255, 255, 0));
            Rlgl.PushMatrix();
            Rlgl.Scalef(factor, factor, 1f);
            draw(new Vector2(LogicalSize / 2f, LogicalSize / 2f));
            Rlgl.PopMatrix();
            Raylib.EndTextureMode();
            return FinalizeBakedTexture(rt, mipmaps);
        }

        static Texture2D BakeAnimatedThumbnail(int size, AnimatedDrawer draw)
        {
            var rt = Raylib.LoadRenderTexture(size, size);
            Raylib.BeginTextureMode(rt);
            Raylib.ClearBackground(new Color(255, 255, 255, 0));
            Rlgl.PushMatrix();
            Rlgl.Translatef(size / 2f, size / 2f, 0f);
            draw(0.35f, 0.7f, Color.White);
            Rlgl.PopMatrix();
            Raylib.EndTextureMode();
            return FinalizeBakedTexture(rt);
        }

        static Texture2D FinalizeBakedTexture(RenderTexture2D rt, bool mipmaps = false)
        {
            Image img = Raylib.LoadImageFromTexture(rt.Texture);
            Raylib.ImageFlipVertical(ref img);
            Texture2D tex = Raylib.LoadTextureFromImage(img);
            if (mipmaps)
            {
                Raylib.GenTextureMipmaps(ref tex);
                Raylib.SetTextureFilter(tex, TextureFilter.Trilinear);
            }
            else
            {
                Raylib.SetTextureFilter(tex, TextureFilter.Bilinear);
            }
            Raylib.UnloadImage(img);
            Raylib.UnloadRenderTexture(rt);
            return tex;
        }

        static float Frac(float x) => x - MathF.Floor(x);

        static Color Fade(Color c, float factor) =>
            new(c.R, c.G, c.B, (int)Math.Clamp(c.A * factor, 0f, 255f));

        static float Hash01(int seed, int salt)
        {
            uint h = (uint)(seed * 374761393 + salt * 668265263 + 1013904223);
            h = (h ^ (h >> 13)) * 1274126177;
            return ((h ^ (h >> 16)) & 0x7FFFFFFF) / (float)0x7FFFFFFF;
        }

        static void DrawSegment(Vector2 a, Vector2 b, float thick, Color? color = null) =>
            DrawPolyline(stackalloc Vector2[] { a, b }, thick, false, color);

        // Animated sprites are re-rendered every frame, so the stroke helpers work on spans and stack memory. They
        // used to allocate three or four Vector2[] per line per frame, which kept the garbage collector busy mid-song.
        static void DrawPolyline(ReadOnlySpan<Vector2> pts, float thick, bool closed, Color? color = null)
        {
            if (pts.Length < 2) return;
            Color col = color ?? Color.White;
            float half = thick * 0.5f;
            int n = pts.Length;
            int segCount = closed ? n : n - 1;

            Span<Vector2> norms = segCount <= 256 ? stackalloc Vector2[segCount] : new Vector2[segCount];
            for (int i = 0; i < segCount; i++)
            {
                Vector2 d = pts[(i + 1) % n] - pts[i];
                float len = d.Length();
                norms[i] = len > 1e-4f ? new Vector2(-d.Y / len, d.X / len) : new Vector2(0, 1);
            }

            Span<Vector2> left = n <= 256 ? stackalloc Vector2[n] : new Vector2[n];
            Span<Vector2> right = n <= 256 ? stackalloc Vector2[n] : new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                Vector2 offset;
                if (!closed && i == 0)
                    offset = norms[0] * half;
                else if (!closed && i == n - 1)
                    offset = norms[segCount - 1] * half;
                else
                {
                    Vector2 nPrev = norms[(i - 1 + segCount) % segCount];
                    Vector2 nNext = norms[i % segCount];
                    Vector2 miter = nPrev + nNext;
                    float mLen = miter.Length();
                    if (mLen < 1e-4f)
                    {
                        offset = nNext * half;
                    }
                    else
                    {
                        miter /= mLen;
                        float dot = Math.Max(0.35f, Vector2.Dot(miter, nNext));
                        offset = miter * (half / dot);
                    }
                }
                left[i] = pts[i] + offset;
                right[i] = pts[i] - offset;
            }

            for (int i = 0; i < segCount; i++)
            {
                int j = (i + 1) % n;
                Raylib.DrawTriangle(left[i], right[i], left[j], col);
                Raylib.DrawTriangle(right[i], right[j], left[j], col);
            }
        }

        static void DrawArc(Vector2 c, float radius, float startDeg, float endDeg, float thick, int steps = 32, Color? color = null)
        {
            float inner = Math.Max(0.5f, radius - thick * 0.5f);
            float outer = radius + thick * 0.5f;
            Raylib.DrawRing(c, inner, outer, startDeg, endDeg, steps, color ?? Color.White);
        }

        static Vector2 EllipsePoint(float rx, float ry, float tiltDeg, float angleRad)
        {
            float lx = MathF.Cos(angleRad) * rx;
            float ly = MathF.Sin(angleRad) * ry;
            float tr = tiltDeg * (MathF.PI / 180f);
            float ct = MathF.Cos(tr), st = MathF.Sin(tr);
            return new Vector2(lx * ct - ly * st, lx * st + ly * ct);
        }

        static void DrawEllipseRing(Vector2 c, float rx, float ry, float tiltDeg, float thick, Color col, int steps = 36)
        {
            Span<Vector2> pts = steps <= 256 ? stackalloc Vector2[steps] : new Vector2[steps];
            for (int i = 0; i < steps; i++)
                pts[i] = c + EllipsePoint(rx, ry, tiltDeg, i * MathF.Tau / steps);
            DrawPolyline(pts, thick, true, col);
        }

        // Point generators hand out slices of a small ring of reusable buffers instead of new arrays. Each result is
        // only valid until 8 more have been requested, which is far more than any drawer keeps alive at once.
        static readonly Vector2[][] pointRing = Enumerable.Range(0, 8).Select(_ => new Vector2[64]).ToArray();
        static int pointRingNext;
        static Span<Vector2> RentPoints(int count)
        {
            if (count > 64) return new Vector2[count];
            var buf = pointRing[pointRingNext];
            pointRingNext = (pointRingNext + 1) % pointRing.Length;
            return buf.AsSpan(0, count);
        }

        static Span<Vector2> Pts3(Vector2 a, Vector2 b, Vector2 c)
        {
            var pts = RentPoints(3);
            pts[0] = a; pts[1] = b; pts[2] = c;
            return pts;
        }

        static Span<Vector2> PolygonPoints(Vector2 c, int sides, float radius, float startDeg)
        {
            var pts = RentPoints(sides);
            for (int i = 0; i < sides; i++)
            {
                float a = (startDeg + i * 360f / sides) * (MathF.PI / 180f);
                pts[i] = c + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius;
            }
            return pts;
        }

        static Span<Vector2> StarPoints(Vector2 c, int spikes, float outerR, float innerR, float startDeg = -90f)
        {
            var pts = RentPoints(spikes * 2);
            for (int i = 0; i < pts.Length; i++)
            {
                float a = (startDeg + i * 180f / spikes) * (MathF.PI / 180f);
                float r = i % 2 == 0 ? outerR : innerR;
                pts[i] = c + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
            }
            return pts;
        }

        static void DrawStarFilled(Vector2 c, int spikes, float outerR, float innerR, Color? color = null)
        {
            Color col = color ?? Color.White;
            var pts = StarPoints(c, spikes, outerR, innerR);
            for (int i = 0; i < pts.Length; i++)
                Raylib.DrawTriangle(c, pts[i], pts[(i + 1) % pts.Length], col);
        }
    }
}