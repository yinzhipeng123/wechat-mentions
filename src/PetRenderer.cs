using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace WechatMentions
{
    // Original tabby artwork. All coordinates belong to our own 208 x 216
    // drawing; no downloaded sprites, fonts, or user photos are involved.
    internal static class PetRenderer
    {
        internal const int CanvasWidth = 208;
        internal const int CanvasHeight = 216;
        private static readonly Color Fur = Color.FromArgb(160, 150, 128);
        private static readonly Color FurLight = Color.FromArgb(192, 181, 156);
        private static readonly Color Outline = Color.FromArgb(65, 61, 52);
        private static readonly Color Stripe = Color.FromArgb(89, 81, 65);
        private static readonly Color Cream = Color.FromArgb(253, 240, 210);
        private static readonly Color Green = Color.FromArgb(27, 149, 108);
        private static readonly Color Mint = Color.FromArgb(182, 224, 201);

        internal static Bitmap Render(Size size, DesktopPetVisualState state, int frame, string bubble, bool hovered)
        { return Render(size, state, frame, bubble, hovered, null, null); }

        internal static Bitmap Render(Size size, DesktopPetVisualState state, int frame, string bubble, bool hovered,
            PetAnimationSnapshot animation, PetTypingSnapshot typing)
        {
            Bitmap bitmap = new Bitmap(Math.Max(1, size.Width), Math.Max(1, size.Height), PixelFormat.Format32bppPArgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                Draw(graphics, new Rectangle(Point.Empty, bitmap.Size), state, frame, bubble, hovered, animation, typing);
            }
            return bitmap;
        }

        internal static void Draw(Graphics graphics, Rectangle bounds, DesktopPetVisualState state, int frame, string bubble, bool hovered)
        { Draw(graphics, bounds, state, frame, bubble, hovered, null, null); }

        internal static void Draw(Graphics graphics, Rectangle bounds, DesktopPetVisualState state, int frame, string bubble, bool hovered,
            PetAnimationSnapshot animation, PetTypingSnapshot typing)
        {
            GraphicsState saved = graphics.Save();
            try
            {
                float scale = Math.Min(bounds.Width / (float)CanvasWidth, bounds.Height / (float)CanvasHeight);
                graphics.TranslateTransform(bounds.Left + (bounds.Width - CanvasWidth * scale) / 2F,
                    bounds.Top + (bounds.Height - CanvasHeight * scale) / 2F);
                graphics.ScaleTransform(scale, scale);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                double phase = frame * Math.PI / 24;
                float breath = (float)Math.Sin(phase) * .9F;
                bool sleeping = state == DesktopPetVisualState.Sleeping;
                bool feeding = state == DesktopPetVisualState.Feeding;
                bool greeting = state == DesktopPetVisualState.Greeting;
                bool hungry = state == DesktopPetVisualState.Hungry;
                bool moving = animation != null && animation.Motion != PetMotion.None;
                bool typingScene = typing != null && typing.Enabled && !sleeping && !feeding && !moving;

                // A softly shaded grounding oval keeps the pet attached to the
                // desktop while the surrounding pixels stay fully transparent.
                Ellipse(graphics, Color.FromArgb(12, 38, 59, 47), 26, 187, 159, 16);
                Ellipse(graphics, Color.FromArgb(15, 38, 59, 47), 37, 188, 139, 11);
                if (moving) DrawNestMotion(graphics, animation, breath, frame);
                else if (sleeping) DrawSleeping(graphics, breath, frame);
                else if (typingScene) DrawTyping(graphics, breath, (float)Math.Sin(phase / 1.4), frame, typing);
                else DrawAwake(graphics, breath, (float)Math.Sin(phase / 1.4), frame, greeting, feeding, hungry);

                if (!String.IsNullOrEmpty(bubble)) DrawBubble(graphics, bubble, hovered);
                else if (moving)
                {
                    float curl = animation.Motion == PetMotion.EnteringNest ? animation.Progress : 1 - animation.Progress;
                    if (curl > .8F)
                    {
                        float marks = curl >= 1 ? 1 : (curl - .8F) / .2F;
                        GraphicsState marksState = graphics.Save();
                        graphics.TranslateTransform(159, 78); graphics.ScaleTransform(marks, marks); graphics.TranslateTransform(-159, -78);
                        DrawSleepMarks(graphics, frame);
                        graphics.Restore(marksState);
                    }
                }
                else if (sleeping) DrawSleepMarks(graphics, frame);
                else if (greeting && !typingScene) DrawSparkles(graphics, 159, 85, Green, frame);
            }
            finally { graphics.Restore(saved); }
        }

        private static void DrawAwake(Graphics g, float breath, float sway, int frame, bool greeting, bool feeding, bool hungry)
        {
            // Share the standing geometry with both ends of the nest motion.
            DrawNestCat(g, 0F, feeding ? 13 + breath : breath, 0, frame, sway, feeding, hungry);
            if (greeting)
            {
                // Raised paw waves without shifting the window or stealing focus.
                GraphicsState pawState = g.Save();
                g.TranslateTransform(147, 158);
                g.RotateTransform(30 + sway * 12);
                Ellipse(g, Outline, -8, -34, 22, 40);
                Ellipse(g, FurLight, -7, -33, 20, 38);
                Ellipse(g, Cream, -8, -42, 25, 26);
                Ellipse(g, Color.FromArgb(218, 172, 160), -1, -30, 11, 10);
                Ellipse(g, Color.FromArgb(218, 172, 160), -3, -37, 5, 5);
                Ellipse(g, Color.FromArgb(218, 172, 160), 4, -39, 5, 5);
                Ellipse(g, Color.FromArgb(218, 172, 160), 11, -35, 4, 5);
                g.Restore(pawState);
            }
            if (hungry || feeding) DrawBowl(g, feeding, frame);
            else DrawLeaf(g, 1F);
        }

        private static void DrawLeaf(Graphics g, float size)
        {
            if (size <= 0) return;
            GraphicsState saved = g.Save();
            g.TranslateTransform(49, 177); g.ScaleTransform(size, size); g.TranslateTransform(-49, -177);
            using (GraphicsPath leaf = new GraphicsPath())
            {
                leaf.AddBezier(49, 185, 39, 180, 41, 169, 50, 169);
                leaf.AddBezier(50, 169, 60, 174, 57, 181, 49, 185);
                Shape(g, leaf, Mint, Color.FromArgb(112, 165, 138), 1);
                Line(g, Color.FromArgb(112, 165, 138), 1, 47, 182, 51, 173);
            }
            g.Restore(saved);
        }

        private static void DrawHead(Graphics g, float x, float y, int frame, bool content, bool hungry)
        {
            GraphicsState saved = g.Save();
            g.TranslateTransform(x, y);
            using (GraphicsPath head = new GraphicsPath())
            {
                head.AddBezier(62, 90, 56, 74, 55, 59, 62, 56);
                head.AddBezier(62, 56, 69, 55, 78, 68, 82, 69);
                head.AddBezier(82, 69, 95, 64, 114, 65, 125, 71);
                head.AddBezier(125, 71, 136, 60, 143, 58, 146, 65);
                head.AddBezier(146, 65, 150, 72, 147, 87, 145, 95);
                head.AddBezier(145, 95, 157, 111, 151, 126, 139, 132);
                head.AddBezier(139, 132, 123, 143, 83, 143, 67, 131);
                head.AddBezier(67, 131, 52, 124, 51, 106, 62, 90);
                head.CloseFigure();
                using (Brush shade = new LinearGradientBrush(new RectangleF(51, 54, 103, 92), FurLight, Fur, LinearGradientMode.Vertical))
                    g.FillPath(shade, head);
                using (Pen pen = new Pen(Outline, 2) { LineJoin = LineJoin.Round }) g.DrawPath(pen, head);
            }
            using (GraphicsPath ear = new GraphicsPath())
            {
                ear.AddBezier(64, 65, 66, 64, 76, 74, 76, 77);
                ear.AddLine(76, 77, 64, 85); ear.CloseFigure();
                Shape(g, ear, Color.FromArgb(199, 158, 150), Color.Empty, 0);
            }
            using (GraphicsPath ear = new GraphicsPath())
            {
                ear.AddBezier(140, 69, 145, 68, 141, 86, 141, 87);
                ear.AddLine(141, 87, 130, 78); ear.CloseFigure();
                Shape(g, ear, Color.FromArgb(199, 158, 150), Color.Empty, 0);
            }
            // Original tabby pattern: a tapered M, cheek bands and a soft muzzle.
            Polygon(g, Stripe, 87, 72, 90, 86, 97, 91, 94, 75);
            Polygon(g, Stripe, 119, 72, 116, 86, 109, 91, 112, 75);
            Polygon(g, Stripe, 99, 69, 102, 82, 105, 83, 109, 69);
            Curve(g, Stripe, 3.5F, 91, 84, 95, 79, 99, 82, 104, 88);
            Curve(g, Stripe, 3.5F, 104, 88, 108, 82, 113, 80, 117, 84);
            Polygon(g, Stripe, 58, 101, 75, 106, 65, 110, 55, 107);
            Polygon(g, Stripe, 55, 114, 74, 116, 64, 121, 55, 120);
            Polygon(g, Stripe, 148, 101, 133, 106, 143, 111, 151, 107);
            Polygon(g, Stripe, 151, 114, 134, 117, 144, 122, 151, 120);
            Ellipse(g, Cream, 87, 115, 24, 18);
            Ellipse(g, Cream, 101, 115, 23, 18);
            Ellipse(g, Cream, 96, 124, 20, 12);

            bool blink = frame % 87 < 3 || content;
            if (blink)
            {
                Arc(g, Outline, 2.5F, 72, 100, 17, 11, 195, 150);
                Arc(g, Outline, 2.5F, 118, 100, 17, 11, 195, 150);
            }
            else
            {
                Eye(g, 74, hungry ? 97 : 94, hungry);
                Eye(g, 119, hungry ? 97 : 94, hungry);
            }
            // Nose and the two halves of a smiling mouth.
            using (GraphicsPath nose = new GraphicsPath())
            {
                nose.AddBezier(100, 117, 100, 115, 108, 115, 109, 117);
                nose.AddBezier(109, 117, 109, 119, 105, 122, 104, 122);
                nose.AddBezier(104, 122, 103, 121, 100, 119, 100, 117);
                Shape(g, nose, Color.FromArgb(196, 142, 132), Color.Empty, 0);
            }
            Arc(g, Outline, 1.4F, 96, 120, 9, 7, 10, 165);
            Arc(g, Outline, 1.4F, 104, 120, 9, 7, 5, 165);
            Ellipse(g, Color.FromArgb(56, 225, 140, 124), 64, 119, 14, 7);
            Ellipse(g, Color.FromArgb(56, 225, 140, 124), 131, 119, 14, 7);
            Line(g, Cream, 1.2F, 54, 114, 72, 119);
            Line(g, Cream, 1.2F, 54, 124, 71, 124);
            Line(g, Cream, 1.2F, 137, 119, 155, 114);
            Line(g, Cream, 1.2F, 138, 124, 155, 126);
            g.Restore(saved);
        }

        private static void Eye(Graphics g, float x, float y, bool hungry)
        {
            Ellipse(g, Outline, x - .8F, y - .8F, 18.6F, 23.6F);
            Ellipse(g, Cream, x, y, 17, 22);
            Ellipse(g, Color.FromArgb(177, 158, 87), x + 2, y + 1, 13.8F, 20);
            Ellipse(g, Color.FromArgb(219, 193, 111), x + 3, y + 8, 12, 12);
            Ellipse(g, Outline, x + (hungry ? 5 : 6), y + 2, 6.6F, 17);
            Ellipse(g, Color.White, x + 4.5F, y + 3.5F, 5, 5.5F);
            Ellipse(g, Color.FromArgb(244, 244, 215), x + 11, y + 14, 2.4F, 3);
        }

        private static void DrawSleeping(Graphics g, float breath, int frame)
        {
            DrawNestBack(g);
            DrawNestCat(g, 1F, breath, 0, frame);
            DrawNestFront(g);
        }

        private static void DrawNestMotion(Graphics g, PetAnimationSnapshot animation, float breath, int frame)
        {
            float progress = Math.Max(0, Math.Min(1, animation.Progress));
            float curl = animation.Motion == PetMotion.EnteringNest ? progress : 1 - progress;
            float sway = (float)Math.Sin(frame * Math.PI / 24 / 1.4);
            if (curl <= 0) { DrawAwake(g, breath, sway, frame, false, false, false); return; }
            if (curl >= 1) { DrawSleeping(g, breath, frame); return; }
            float smooth = curl * curl * (3 - 2 * curl);
            // The nest slides up from below the canvas, and retraces that same
            // path on departure. Its first visible pixel arrives gradually.
            float nestProgress = Math.Min(1, curl * 3);
            float nestOffset = 108 * (1 - nestProgress * nestProgress * (3 - 2 * nestProgress));
            GraphicsState nest = g.Save(); g.TranslateTransform(0, nestOffset); DrawNestBack(g); g.Restore(nest);
            GraphicsState saved = g.Save();
            g.TranslateTransform((float)Math.Sin(smooth * Math.PI) * 23,
                -(float)Math.Sin(smooth * Math.PI) * 19);
            float stride = (float)Math.Sin(curl * Math.PI * 8) * (1 - smooth) * 4;
            DrawNestCat(g, smooth, breath, stride, frame, sway * (1 - smooth), false, false);
            g.Restore(saved);
            DrawLeaf(g, 1 - smooth);
            nest = g.Save(); g.TranslateTransform(0, nestOffset); DrawNestFront(g); g.Restore(nest);
        }

        private static void DrawNestCat(Graphics g, float curl, float breath, float stride, int frame,
            float sway = 0, bool content = false, bool hungry = false)
        {
            float remaining = 1 - curl;
            using (GraphicsPath body = new GraphicsPath())
            {
                body.AddBezier(Mix(76, 76, curl), Mix(124, 106, curl), Mix(62, 61, curl), Mix(136, 118, curl),
                    Mix(61, 61, curl), Mix(168, 159, curl), Mix(65, 66, curl), Mix(182, 167, curl));
                body.AddBezier(Mix(65, 66, curl), Mix(182, 167, curl), Mix(82, 88, curl), Mix(193, 177, curl),
                    Mix(125, 148, curl), Mix(192, 175, curl), Mix(141, 159, curl), Mix(180, 163, curl));
                body.AddBezier(Mix(141, 159, curl), Mix(180, 163, curl), Mix(141, 165, curl), Mix(146, 117, curl),
                    Mix(133, 137, curl), Mix(128, 90, curl), Mix(123, 76, curl), Mix(123, 106, curl));
                body.CloseFigure();
                Shape(g, body, Fur, Outline, 2);
                GraphicsState clip = g.Save(); g.SetClip(body, CombineMode.Intersect);
                if (remaining > 0)
                    Ellipse(g, FurLight, Mix(81, 93, curl), Mix(133, 143, curl), 44 * remaining, 45 * remaining);
                for (int band = 0; band < 3; band++)
                {
                    float y = Mix(140 + band * 11, 121 + band * 12, curl);
                    Curve(g, Stripe, Mix(4, 5, curl), Mix(137, 162, curl), y, Mix(132, 156, curl), y,
                        Mix(129, 150, curl), y + 6, Mix(125, 143, curl), y + 7);
                    Curve(g, Stripe, 4, Mix(66, 64, curl), y, Mix(70, 71, curl), y - 2,
                        Mix(75, 75, curl), y + 3, Mix(80, 79, curl), y + 3);
                }
                if (curl > 0)
                    for (int band = 0; band < 3; band++)
                        Curve(g, Color.FromArgb((int)(curl * 255), Stripe), 5, 105 + band * 15, Mix(118, 101, curl),
                            102 + band * 15, Mix(125, 108, curl), 106 + band * 15, Mix(131, 114, curl), 100 + band * 15, Mix(137, 120, curl));
                g.Restore(clip);
            }
            using (GraphicsPath tail = new GraphicsPath())
            using (Pen outer = new Pen(Outline, Mix(20, 19, curl)))
            using (Pen inner = new Pen(FurLight, Mix(16, 15, curl)))
            {
                outer.StartCap = outer.EndCap = inner.StartCap = inner.EndCap = LineCap.Round;
                float tailX = Mix(164 + sway * 4, 78, curl), tailY = Mix(132, 150, curl);
                tail.AddBezier(Mix(136, 144, curl), Mix(174, 145, curl), Mix(181, 149, curl), Mix(185, 177, curl),
                    Mix(186 + sway * 6, 89, curl), Mix(132, 174, curl), tailX, tailY);
                tail.AddBezier(tailX, tailY, Mix(151, 78, curl), Mix(132, 150, curl),
                    Mix(153, 78, curl), Mix(146, 150, curl), Mix(162, 78, curl), Mix(148, 150, curl));
                g.DrawPath(outer, tail); g.DrawPath(inner, tail);
                using (GraphicsPath clip = (GraphicsPath)tail.Clone())
                {
                    clip.Widen(inner);
                    GraphicsState saved = g.Save(); g.SetClip(clip, CombineMode.Intersect);
                    for (int band = 0; band < 5; band++)
                        Line(g, Stripe, 5, Mix(149 + band * 4, 70 + band * 14, curl), Mix(180 - band * 12, 161, curl),
                            Mix(190, 95 + band * 14, curl), Mix(185 - band * 12, 169, curl));
                    g.Restore(saved);
                }
            }
            // The chest and socks fold with the same geometry instead of
            // being replaced by a second standing drawing at the boundary.
            if (remaining > 0)
            {
                GraphicsState bibState = g.Save();
                g.TranslateTransform(104, 145); g.ScaleTransform(remaining, remaining); g.TranslateTransform(-104, -145);
                using (GraphicsPath bib = new GraphicsPath())
                {
                    bib.AddBezier(90, 135, 96, 138, 114, 138, 119, 134);
                    bib.AddBezier(119, 134, 120, 146, 107, 156, 104, 158);
                    bib.AddBezier(104, 158, 98, 154, 88, 146, 90, 135);
                    Shape(g, bib, Cream, Color.Empty, 0);
                }
                g.Restore(bibState);
            }
            float pawY = Mix(178, 159, curl);
            if (remaining > 0)
            {
                Ellipse(g, FurLight, Mix(72, 69, curl), pawY - 21 * remaining + stride, 24, 34 * remaining);
                Ellipse(g, FurLight, Mix(112, 91, curl), pawY - 21 * remaining - stride, 24, 34 * remaining);
                Line(g, Color.FromArgb((int)(255 * remaining), Stripe), 3, Mix(74, 70, curl), pawY - 9 + stride,
                    Mix(91, 91, curl), pawY - 8 + stride);
                Line(g, Color.FromArgb((int)(255 * remaining), Stripe), 3, Mix(115, 95, curl), pawY - 9 - stride,
                    Mix(134, 111, curl), pawY - 8 - stride);
            }
            Ellipse(g, Cream, Mix(72, 67, curl), pawY + stride, Mix(26, 36, curl), Mix(15, 14, curl));
            Ellipse(g, Cream, Mix(111, 88, curl), pawY - stride, Mix(27, 31, curl), Mix(15, 14, curl));
            Color toe = Color.FromArgb((int)(255 * remaining), 190, 178, 151);
            Line(g, toe, 1, Mix(79, 79, curl), pawY + 7 + stride, Mix(79, 79, curl), pawY + 12 + stride);
            Line(g, toe, 1, Mix(87, 87, curl), pawY + 7 + stride, Mix(87, 87, curl), pawY + 13 + stride);
            Line(g, toe, 1, Mix(119, 96, curl), pawY + 7 - stride, Mix(119, 96, curl), pawY + 12 - stride);
            Line(g, toe, 1, Mix(127, 104, curl), pawY + 7 - stride, Mix(127, 104, curl), pawY + 13 - stride);
            GraphicsState head = g.Save();
            float size = Mix(1, .73F, curl);
            g.TranslateTransform(Mix(104, 80, curl), Mix(104, 142, curl) + breath);
            g.RotateTransform(Mix(0, -13, curl)); g.ScaleTransform(size, size); g.TranslateTransform(-104, -104);
            using (GraphicsPath scarf = new GraphicsPath())
            {
                scarf.AddBezier(73, 126, 88, 120, 128, 119, 139, 126);
                scarf.AddBezier(139, 126, 131, 132, 120, 134, 116, 140);
                scarf.AddLine(116, 140, 100, 153); scarf.AddLine(100, 153, 91, 134);
                scarf.AddBezier(91, 134, 82, 133, 77, 132, 73, 126); scarf.CloseFigure();
                Shape(g, scarf, Green, Color.FromArgb(22, 115, 84), 1.5F);
            }
            Line(g, Mint, 1, 98, 138, 101, 145);
            DrawHead(g, 0, 0, frame, curl > .72F || content, hungry);
            g.Restore(head);
        }

        private static void DrawNestBack(Graphics g)
        {
            Ellipse(g, Color.FromArgb(211, 181, 135), 29, 141, 153, 55);
            Ellipse(g, Color.FromArgb(242, 221, 183), 28, 135, 155, 49);
            Ellipse(g, Color.FromArgb(131, 172, 137), 38, 140, 133, 35);
            Ellipse(g, Color.FromArgb(185, 216, 184), 44, 144, 122, 25);
        }

        private static void DrawNestFront(Graphics g)
        {
            using (GraphicsPath rim = new GraphicsPath())
            {
                rim.AddBezier(30, 158, 59, 184, 150, 186, 181, 158);
                rim.AddBezier(181, 158, 180, 180, 165, 195, 109, 198);
                rim.AddBezier(109, 198, 62, 197, 35, 182, 30, 158);
                Shape(g, rim, Color.FromArgb(228, 200, 158), Color.FromArgb(183, 151, 108), 1.5F);
            }
            Curve(g, Color.FromArgb(252, 229, 191), 2.8F, 33, 163, 66, 186, 145, 187, 177, 162);
            for (int stitch = 46; stitch <= 167; stitch += 12)
                Line(g, Color.FromArgb(187, 155, 112), .9F, stitch,
                    180 + (float)(Math.Sin((stitch - 46) / 121.0 * Math.PI) * 10), stitch - 2,
                    173 + (float)(Math.Sin((stitch - 46) / 121.0 * Math.PI) * 10));
            using (GraphicsPath badge = RoundRect(new RectangleF(91, 181, 32, 16), 7))
                Shape(g, badge, Green, Color.FromArgb(20, 114, 80), 1);
            Paw(g, 102, 183, Cream, .5F);
        }

        private static void DrawTyping(Graphics g, float breath, float sway, int frame, PetTypingSnapshot typing)
        {
            PetKeyCap left = null, right = null;
            int displayKey = -1;
            foreach (int key in typing.PressedKeys)
            {
                PetKeyCap cap = PetKeyboardLayout.Find(key);
                if (displayKey < 0 || (displayKey >= 160 && displayKey <= 165)) displayKey = key;
                if (cap == null) continue;
                if (cap.RightPaw)
                { if (right == null || IsModifier(right.VirtualKey)) right = cap; }
                else if (left == null || IsModifier(left.VirtualKey)) left = cap;
            }
            DrawAwake(g, breath, sway * .5F, frame, false, false, false);
            DrawTypingArm(g, left, false, false);
            DrawTypingArm(g, right, true, false);
            DrawKeyboard(g, typing);
            DrawTypingArm(g, left, false, true);
            DrawTypingArm(g, right, true, true);
            if (displayKey >= 0)
            {
                string label = PetKeyboardLayout.Name(displayKey);
                Box(g, new RectangleF(157, 69, 44, 26), 7, Color.FromArgb(251, 252, 236), Color.FromArgb(137, 170, 131), 1.1F);
                Box(g, new RectangleF(160, 71, 38, 20), 5, Color.FromArgb(231, 240, 218), Color.Empty, 0);
                using (Font font = new Font("Segoe UI", label.Length <= 2 ? 12 : label.Length <= 5 ? 8 : 6.5F, FontStyle.Bold, GraphicsUnit.Pixel))
                using (Brush ink = new SolidBrush(Green))
                using (StringFormat format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(label, font, ink, new RectangleF(160, 71, 38, 20), format);
                if (typing.PressedKeys.Count > 1)
                    using (Font font = new Font("Segoe UI", 6.5F, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (Brush ink = new SolidBrush(Green)) g.DrawString("+" + (typing.PressedKeys.Count - 1), font, ink, 189, 96);
            }
        }

        private static void DrawKeyboard(Graphics g, PetTypingSnapshot typing)
        {
            Box(g, new RectangleF(5, 150, 198, 56), 6, Color.FromArgb(45, 63, 47), Color.FromArgb(34, 47, 35), 1.2F);
            Box(g, new RectangleF(5, 148, 198, 56), 6, Color.FromArgb(222, 230, 214), Color.FromArgb(119, 143, 115), 1.1F);
            using (Font small = new Font("Segoe UI", 3.5F, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Font letters = new Font("Segoe UI", 4.4F, FontStyle.Bold, GraphicsUnit.Pixel))
            using (StringFormat format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap })
            {
                foreach (PetKeyCap key in PetKeyboardLayout.Keys)
                {
                    bool pressed = typing.IsPressed(key.VirtualKey);
                    RectangleF box = key.Bounds;
                    if (pressed)
                    {
                        Box(g, new RectangleF(box.X - .7F, box.Y - .7F, box.Width + 1.4F, box.Height + 1.4F), 1.8F,
                            Color.FromArgb(118, 195, 127), Color.FromArgb(51, 128, 73), .55F);
                        box.Y += .6F;
                    }
                    else Box(g, new RectangleF(box.X, box.Y + 1, box.Width, box.Height), 1.1F,
                        Color.FromArgb(172, 186, 163), Color.Empty, 0);
                    Box(g, box, 1.1F, pressed ? Green : Color.FromArgb(248, 248, 231),
                        pressed ? Color.FromArgb(24, 85, 60) : Color.FromArgb(184, 198, 172), .45F);
                    using (Brush ink = new SolidBrush(pressed ? Color.White : Color.FromArgb(86, 104, 80)))
                        g.DrawString(key.Label, key.Label.Length == 1 ? letters : small, ink, box, format);
                }
            }
            Ellipse(g, Green, 192, 152, 2, 2);
        }

        private static void DrawTypingArm(Graphics g, PetKeyCap key, bool right, bool paws)
        {
            float shoulderX = right ? 132 : 74;
            float x = key == null ? (right ? 91 : 45) : key.Bounds.Left + key.Bounds.Width / 2;
            float y = key == null ? 172 : key.Bounds.Top + key.Bounds.Height / 2;
            if (!paws)
            {
                // Most of the reaching forearm is behind the keyboard, keeping
                // the pose compact even when the paw reaches the number pad.
                using (GraphicsPath arm = new GraphicsPath())
                using (Pen outside = new Pen(Outline, 14) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                using (Pen inside = new Pen(Fur, 11.5F) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    arm.AddBezier(shoulderX, 145, shoulderX + (right ? 8 : -8), 153, x, y - 13, x, y - 5);
                    g.DrawPath(outside, arm); g.DrawPath(inside, arm);
                }
                return;
            }
            if (key == null) y -= 5;
            Box(g, new RectangleF(x - 8, y - 7, 16, 11), 5, Cream, Outline, 1);
            Line(g, Color.FromArgb(184, 164, 133), .75F, x - 3, y, x - 3, y + 3);
            Line(g, Color.FromArgb(184, 164, 133), .75F, x + 3, y, x + 3, y + 3);
            if (key != null)
            {
                Line(g, Color.FromArgb(223, 196, 123), 1.1F, x - 10, y - 5, x - 13, y - 8);
                Line(g, Color.FromArgb(223, 196, 123), 1.1F, x + 10, y - 5, x + 13, y - 8);
                Line(g, Color.FromArgb(139, 231, 151), 1.2F, x - 3, y + 5, x + 3, y + 5);
            }
        }

        private static void DrawBowl(Graphics g, bool filled, int frame)
        {
            Ellipse(g, Color.FromArgb(20, 35, 54, 42), 39, 195, 57, 8);
            using (GraphicsPath bowl = new GraphicsPath())
            {
                bowl.AddBezier(41, 181, 42, 195, 45, 201, 67, 201);
                bowl.AddBezier(67, 201, 89, 201, 92, 195, 93, 181);
                bowl.CloseFigure();
                Shape(g, bowl, Mint, Color.FromArgb(97, 158, 127), 1.5F);
            }
            Ellipse(g, Color.FromArgb(87, 141, 112), 41, 174, 52, 14);
            Ellipse(g, Color.FromArgb(69, 109, 87), 46, 177, 42, 8);
            if (filled)
            {
                for (int i = 0; i < 6; i++) Ellipse(g, Color.FromArgb(192 + i * 3, 143 + i * 3, 91), 49 + i * 5, 177 + (i % 2) * 2, 7, 6);
                DrawSparkles(g, 41, 158, Color.FromArgb(220, 177, 93), frame);
            }
            Paw(g, 63, 188, Color.FromArgb(255, 255, 244), .45F);
        }

        private static void DrawSleepMarks(Graphics g, int frame)
        {
            float rise = (frame % 12) * .6F;
            using (Font small = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel))
            using (Font big = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel))
            using (Brush brush = new SolidBrush(Color.FromArgb(132, 90, 147, 119)))
            {
                g.DrawString("z", small, brush, 143, 87 - rise);
                g.DrawString("Z", big, brush, 157, 64 - rise);
            }
            Ellipse(g, Color.FromArgb(71, 128, 97), 178, 62 - rise, 3, 3);
        }

        private static void DrawSparkles(Graphics g, float x, float y, Color color, int frame)
        {
            float size = 3 + (frame % 4) * .3F;
            Line(g, color, 1.7F, x - size, y, x + size, y);
            Line(g, color, 1.7F, x, y - size, x, y + size);
            Ellipse(g, Color.FromArgb(180, color), x + 10, y + 9, 3, 3);
        }

        private static void DrawBubble(Graphics g, string text, bool hovered)
        {
            using (GraphicsPath shadow = RoundRect(new RectangleF(6, 5, 196, 47), 13))
                Shape(g, shadow, Color.FromArgb(18, 32, 76, 51), Color.Empty, 0);
            using (GraphicsPath background = RoundRect(new RectangleF(5, 3, 196, 45), 13))
                Shape(g, background, Color.FromArgb(253, 255, 250), hovered ? Green : Color.FromArgb(182, 211, 192), 1.2F);
            using (GraphicsPath point = new GraphicsPath())
            {
                point.AddPolygon(new[] { new PointF(91, 47), new PointF(103, 55), new PointF(112, 47) });
                Shape(g, point, Color.FromArgb(253, 255, 250), Color.Empty, 0);
                Line(g, Color.FromArgb(182, 211, 192), 1.2F, 91, 48, 103, 55);
                Line(g, Color.FromArgb(182, 211, 192), 1.2F, 103, 55, 112, 48);
            }
            using (Font font = new Font("Microsoft YaHei UI", 11.5F, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Brush brush = new SolidBrush(Color.FromArgb(32, 80, 59)))
            using (StringFormat format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                g.DrawString(text, font, brush, new RectangleF(13, 6, 180, 38), format);
        }

        private static void Paw(Graphics g, float x, float y, Color color, float scale)
        {
            GraphicsState saved = g.Save(); g.TranslateTransform(x, y); g.ScaleTransform(scale, scale);
            Ellipse(g, color, 0, 9, 16, 12); Ellipse(g, color, -4, 2, 6, 8);
            Ellipse(g, color, 3, -3, 6, 9); Ellipse(g, color, 11, -2, 6, 9); Ellipse(g, color, 18, 3, 6, 8);
            g.Restore(saved);
        }

        private static GraphicsPath RoundRect(RectangleF box, float radius)
        {
            radius = Math.Min(radius, Math.Min(box.Width, box.Height) / 2);
            GraphicsPath path = new GraphicsPath(); float d = radius * 2;
            path.AddArc(box.Left, box.Top, d, d, 180, 90); path.AddArc(box.Right - d, box.Top, d, d, 270, 90);
            path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90); path.AddArc(box.Left, box.Bottom - d, d, d, 90, 90);
            path.CloseFigure(); return path;
        }

        private static void Shape(Graphics g, GraphicsPath path, Color fill, Color stroke, float width)
        {
            using (Brush brush = new SolidBrush(fill)) g.FillPath(brush, path);
            if (width > 0 && !stroke.IsEmpty) using (Pen pen = new Pen(stroke, width) { LineJoin = LineJoin.Round }) g.DrawPath(pen, path);
        }
        private static void Ellipse(Graphics g, Color color, float x, float y, float width, float height)
        { using (Brush brush = new SolidBrush(color)) g.FillEllipse(brush, x, y, width, height); }
        private static void Line(Graphics g, Color color, float width, float x1, float y1, float x2, float y2)
        { using (Pen pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(pen, x1, y1, x2, y2); }
        private static void Arc(Graphics g, Color color, float width, float x, float y, float w, float h, float start, float sweep)
        { using (Pen pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(pen, x, y, w, h, start, sweep); }
        private static float Mix(float a, float b, float progress) { return a + (b - a) * progress; }
        private static bool IsModifier(int key) { return key >= 160 && key <= 165 || key == 91 || key == 92; }
        private static void Curve(Graphics g, Color color, float width, float x1, float y1, float x2, float y2, float x3, float y3, float x4, float y4)
        { using (Pen pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawBezier(pen, x1, y1, x2, y2, x3, y3, x4, y4); }
        private static void Polygon(Graphics g, Color fill, params float[] coordinates)
        {
            PointF[] points = new PointF[coordinates.Length / 2];
            for (int index = 0; index < points.Length; index++) points[index] = new PointF(coordinates[index * 2], coordinates[index * 2 + 1]);
            using (GraphicsPath path = new GraphicsPath()) { path.AddPolygon(points); Shape(g, path, fill, Color.Empty, 0); }
        }
        private static void Box(Graphics g, RectangleF bounds, float radius, Color fill, Color stroke, float width)
        { using (GraphicsPath path = RoundRect(bounds, radius)) Shape(g, path, fill, stroke, width); }
    }
}
