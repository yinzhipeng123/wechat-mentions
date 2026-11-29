using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace WechatMentions
{
    // Original geometric artwork. All coordinates belong to our own 208 x 216
    // drawing; no downloaded sprites, fonts, or user photos are involved.
    internal static class PetRenderer
    {
        internal const int CanvasWidth = 208;
        internal const int CanvasHeight = 216;
        private static readonly Color Fur = Color.FromArgb(47, 55, 59);
        private static readonly Color FurLight = Color.FromArgb(64, 74, 77);
        private static readonly Color Outline = Color.FromArgb(33, 42, 45);
        private static readonly Color Cream = Color.FromArgb(253, 240, 210);
        private static readonly Color Green = Color.FromArgb(27, 149, 108);
        private static readonly Color Mint = Color.FromArgb(182, 224, 201);

        internal static Bitmap Render(Size size, DesktopPetVisualState state, int frame, string bubble, bool hovered)
        {
            Bitmap bitmap = new Bitmap(Math.Max(1, size.Width), Math.Max(1, size.Height), PixelFormat.Format32bppPArgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                Draw(graphics, new Rectangle(Point.Empty, bitmap.Size), state, frame, bubble, hovered);
            }
            return bitmap;
        }

        internal static void Draw(Graphics graphics, Rectangle bounds, DesktopPetVisualState state, int frame, string bubble, bool hovered)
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
                double phase = frame * Math.PI / 12;
                float breath = (float)Math.Sin(phase) * 1.2F;
                bool sleeping = state == DesktopPetVisualState.Sleeping;
                bool feeding = state == DesktopPetVisualState.Feeding;
                bool greeting = state == DesktopPetVisualState.Greeting;
                bool hungry = state == DesktopPetVisualState.Hungry;

                // A softly shaded grounding oval keeps the pet attached to the
                // desktop while the surrounding pixels stay fully transparent.
                Ellipse(graphics, Color.FromArgb(12, 38, 59, 47), 26, 187, 159, 16);
                Ellipse(graphics, Color.FromArgb(15, 38, 59, 47), 37, 188, 139, 11);
                if (sleeping) DrawSleeping(graphics, breath, frame);
                else DrawAwake(graphics, breath, (float)Math.Sin(phase / 1.4), frame, greeting, feeding, hungry);

                if (!String.IsNullOrEmpty(bubble)) DrawBubble(graphics, bubble, hovered);
                else if (sleeping) DrawSleepMarks(graphics, frame);
                else if (greeting) DrawSparkles(graphics, 151, 88, Green, frame);
            }
            finally { graphics.Restore(saved); }
        }

        private static void DrawAwake(Graphics g, float breath, float sway, int frame, bool greeting, bool feeding, bool hungry)
        {
            // Curled tail, made from a smooth stroke rather than a rigid polygon.
            using (GraphicsPath tail = new GraphicsPath())
            using (Pen shadow = new Pen(Outline, 20))
            using (Pen fur = new Pen(FurLight, 16))
            {
                shadow.StartCap = shadow.EndCap = fur.StartCap = fur.EndCap = LineCap.Round;
                tail.AddBezier(136, 174, 181, 185, 186 + sway * 6, 132, 164 + sway * 4, 132);
                tail.AddBezier(164 + sway * 4, 132, 151, 132, 153, 146, 162, 148);
                g.DrawPath(shadow, tail);
                g.DrawPath(fur, tail);
            }

            // The body leans forward while eating, and gently breathes otherwise.
            float headDrop = feeding ? 13 + breath : breath;
            using (GraphicsPath body = new GraphicsPath())
            {
                body.AddBezier(76, 124, 62, 136, 61, 168, 65, 182);
                body.AddBezier(65, 182, 82, 193, 125, 192, 141, 180);
                body.AddBezier(141, 180, 141, 146, 133, 128, 123, 123);
                body.CloseFigure();
                Shape(g, body, Fur, Outline, 2);
            }
            Ellipse(g, Color.FromArgb(72, 82, 84), 81, 133, 44, 45);
            // Tiny cream bib and matching socks make the character distinct.
            using (GraphicsPath bib = new GraphicsPath())
            {
                bib.AddBezier(90, 135, 96, 138, 114, 138, 119, 134);
                bib.AddBezier(119, 134, 120, 146, 107, 156, 104, 158);
                bib.AddBezier(104, 158, 98, 154, 88, 146, 90, 135);
                Shape(g, bib, Cream, Color.Empty, 0);
            }
            Ellipse(g, FurLight, 72, 157, 24, 34);
            Ellipse(g, Cream, 72, 178, 26, 15);
            Ellipse(g, FurLight, 112, 157, 24, 34);
            Ellipse(g, Cream, 111, 178, 27, 15);
            Line(g, Color.FromArgb(190, 178, 151), 1, 79, 185, 79, 190);
            Line(g, Color.FromArgb(190, 178, 151), 1, 87, 185, 87, 191);
            Line(g, Color.FromArgb(190, 178, 151), 1, 119, 185, 119, 190);
            Line(g, Color.FromArgb(190, 178, 151), 1, 127, 185, 127, 190);

            // Soft triangular neckerchief with an off-centre stitched leaf badge.
            using (GraphicsPath scarf = new GraphicsPath())
            {
                scarf.AddBezier(73, 126, 88, 120, 128, 119, 139, 126);
                scarf.AddBezier(139, 126, 131, 132, 120, 134, 116, 140);
                scarf.AddLine(116, 140, 100, 153);
                scarf.AddLine(100, 153, 91, 134);
                scarf.AddBezier(91, 134, 82, 133, 77, 132, 73, 126);
                scarf.CloseFigure();
                Shape(g, scarf, Green, Color.FromArgb(22, 115, 84), 1.5F);
            }
            Line(g, Mint, 1, 98, 138, 101, 145);
            GraphicsState headState = g.Save();
            g.TranslateTransform(0, headDrop);
            DrawHead(g, 0, 0, frame, feeding, hungry);
            g.Restore(headState);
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
            else
            {
                // A little paper leaf by the feet suggests calm office company.
                using (GraphicsPath leaf = new GraphicsPath())
                {
                    leaf.AddBezier(49, 185, 39, 180, 41, 169, 50, 169);
                    leaf.AddBezier(50, 169, 60, 174, 57, 181, 49, 185);
                    Shape(g, leaf, Mint, Color.FromArgb(112, 165, 138), 1);
                    Line(g, Color.FromArgb(112, 165, 138), 1, 47, 182, 51, 173);
                }
            }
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
                Shape(g, head, Fur, Outline, 2);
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
            // One small cream forehead tuft and wider muzzle personalise the face.
            using (GraphicsPath tuft = new GraphicsPath())
            {
                tuft.AddBezier(91, 71, 97, 68, 106, 68, 110, 71);
                tuft.AddLine(110, 71, 103, 80); tuft.AddLine(103, 80, 100, 75);
                tuft.AddLine(100, 75, 96, 79); tuft.CloseFigure();
                Shape(g, tuft, Cream, Color.Empty, 0);
            }
            Ellipse(g, Color.FromArgb(63, 73, 77), 62, 107, 26, 18);
            Ellipse(g, Color.FromArgb(63, 73, 77), 123, 107, 23, 18);
            Ellipse(g, Cream, 88, 115, 33, 19);

            bool blink = frame % 29 == 0 || content;
            if (blink)
            {
                Arc(g, Cream, 2.8F, 72, 100, 17, 11, 195, 150);
                Arc(g, Cream, 2.8F, 118, 100, 17, 11, 195, 150);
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
            Line(g, Color.FromArgb(167, 183, 179), 1.2F, 57, 114, 71, 117);
            Line(g, Color.FromArgb(167, 183, 179), 1.2F, 57, 122, 70, 121);
            Line(g, Color.FromArgb(167, 183, 179), 1.2F, 138, 117, 151, 113);
            Line(g, Color.FromArgb(167, 183, 179), 1.2F, 139, 121, 152, 122);
            g.Restore(saved);
        }

        private static void Eye(Graphics g, float x, float y, bool hungry)
        {
            Ellipse(g, Cream, x, y, 16, 21);
            Ellipse(g, Color.FromArgb(187, 205, 157), x + 3, y + 3, 11, 17);
            Ellipse(g, Outline, x + (hungry ? 5 : 6), y + 4, 7, 15);
            Ellipse(g, Color.White, x + 5, y + 4, 4, 5);
            Ellipse(g, Color.FromArgb(230, 248, 237), x + 10, y + 14, 2, 2);
        }

        private static void DrawSleeping(Graphics g, float breath, int frame)
        {
            // Round woven basket with a mint cushion and contrasting stitched rim.
            Ellipse(g, Color.FromArgb(211, 181, 135), 30, 141, 150, 55);
            Ellipse(g, Color.FromArgb(242, 221, 183), 29, 135, 152, 49);
            Ellipse(g, Color.FromArgb(155, 191, 165), 40, 140, 130, 35);
            Ellipse(g, Color.FromArgb(192, 220, 195), 45, 144, 120, 25);

            GraphicsState sleeping = g.Save();
            g.TranslateTransform(0, breath);
            using (GraphicsPath curledBody = new GraphicsPath())
            {
                curledBody.AddBezier(65, 145, 64, 105, 95, 90, 127, 101);
                curledBody.AddBezier(127, 101, 152, 107, 166, 131, 157, 155);
                curledBody.AddBezier(157, 155, 139, 173, 85, 170, 65, 145);
                Shape(g, curledBody, Fur, Outline, 2);
            }
            Ellipse(g, FurLight, 93, 107, 55, 45);
            using (GraphicsPath tail = new GraphicsPath())
            using (Pen outer = new Pen(Outline, 21))
            using (Pen inner = new Pen(FurLight, 17))
            {
                outer.StartCap = outer.EndCap = inner.StartCap = inner.EndCap = LineCap.Round;
                tail.AddBezier(142, 146, 140, 171, 91, 170, 80, 151);
                g.DrawPath(outer, tail); g.DrawPath(inner, tail);
            }
            // Sleeping head is deliberately smaller and tucked onto the paw.
            GraphicsState head = g.Save();
            g.TranslateTransform(7, 77);
            g.RotateTransform(-12);
            g.ScaleTransform(.76F, .76F);
            DrawHead(g, -9, -25, frame, true, false);
            g.Restore(head);
            Ellipse(g, Cream, 68, 158, 38, 12);
            Line(g, Color.FromArgb(189, 173, 142), 1, 80, 161, 80, 167);
            Line(g, Color.FromArgb(189, 173, 142), 1, 87, 161, 87, 168);
            g.Restore(sleeping);

            using (GraphicsPath rim = new GraphicsPath())
            {
                rim.AddBezier(31, 158, 59, 184, 148, 186, 179, 158);
                rim.AddBezier(179, 158, 179, 180, 165, 194, 109, 198);
                rim.AddBezier(109, 198, 62, 197, 36, 182, 31, 158);
                Shape(g, rim, Color.FromArgb(228, 200, 158), Color.FromArgb(183, 151, 108), 1.5F);
            }
            for (int stitch = 46; stitch <= 167; stitch += 12)
                Line(g, Color.FromArgb(200, 169, 124), 1, stitch, 180 + (float)(Math.Sin((stitch - 46) / 121.0 * Math.PI) * 10), stitch - 2, 173 + (float)(Math.Sin((stitch - 46) / 121.0 * Math.PI) * 10));
            using (GraphicsPath badge = RoundRect(new RectangleF(91, 181, 32, 16), 7))
                Shape(g, badge, Green, Color.FromArgb(20, 114, 80), 1);
            Paw(g, 102, 183, Color.FromArgb(241, 247, 225), .5F);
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
    }
}
