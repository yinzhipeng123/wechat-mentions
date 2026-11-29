using System;
using System.Collections.Generic;
using System.Drawing;

namespace WechatMentions
{
    // A physical key map, not a text/character map. Positions are in the pet's
    // original 208 x 216 canvas and remain independent of keyboard language.
    internal sealed class PetKeyCap
    {
        internal int VirtualKey { get; private set; }
        internal string Label { get; private set; }
        internal RectangleF Bounds { get; private set; }
        internal bool RightPaw { get { return Bounds.Left + Bounds.Width / 2F >= 62F; } }
        internal PetKeyCap(int key, string label, RectangleF bounds)
        { VirtualKey = key; Label = label; Bounds = bounds; }
    }

    internal static class PetKeyboardLayout
    {
        private const float Unit = 8F;
        private static readonly IReadOnlyList<PetKeyCap> keys = Build().AsReadOnly();
        internal static IReadOnlyList<PetKeyCap> Keys { get { return keys; } }

        internal static PetKeyCap Find(int key)
        {
            foreach (PetKeyCap cap in keys) if (cap.VirtualKey == key) return cap;
            return null;
        }

        internal static string Name(int key)
        {
            PetKeyCap cap = Find(key);
            if (cap != null) return cap.Label;
            if (key >= 112 && key <= 135) return "F" + (key - 111);
            switch (key)
            {
                case 16: return "Shift";
                case 17: return "Ctrl";
                case 18: return "Alt";
                case 173: return "Mute";
                case 174: return "Vol -";
                case 175: return "Vol +";
                case 176: return "Next";
                case 177: return "Prev";
                case 178: return "Stop";
                case 179: return "Play";
                case 166: return "Back";
                case 167: return "Next";
                case 168: return "Reload";
                case 170: return "Search";
                default: return "Key " + key.ToString("X2");
            }
        }

        private static List<PetKeyCap> Build()
        {
            var result = new List<PetKeyCap>();
            Add(result, 27, "Esc", 0, 153, 1);
            for (int index = 0; index < 12; index++)
                Add(result, 112 + index, "F" + (index + 1), 1.8F + index + index / 4 * .4F, 153, 1);
            Add(result, 44, "Prt", 15.6F, 153, 1);
            Add(result, 145, "Scr", 16.6F, 153, 1);
            Add(result, 19, "Pause", 17.6F, 153, 1);
            Add(result, 192, "`", 0, 161, 1);
            for (int index = 0; index < 10; index++)
                Add(result, index == 9 ? 48 : 49 + index, ((index + 1) % 10).ToString(), index + 1, 161, 1);
            Add(result, 189, "-", 11, 161, 1); Add(result, 187, "=", 12, 161, 1);
            Add(result, 8, "Bksp", 13, 161, 2);
            Add(result, 9, "Tab", 0, 169, 1.5F);
            Row(result, "QWERTYUIOP", 1.5F, 169);
            Add(result, 219, "[", 11.5F, 169, 1); Add(result, 221, "]", 12.5F, 169, 1);
            Add(result, 220, "\\", 13.5F, 169, 1.5F);
            Add(result, 20, "Caps", 0, 177, 1.8F); Row(result, "ASDFGHJKL", 1.8F, 177);
            Add(result, 186, ";", 10.8F, 177, 1); Add(result, 222, "'", 11.8F, 177, 1);
            Add(result, 13, "Enter", 12.8F, 177, 2.2F);
            Add(result, 160, "Shift", 0, 185, 2.2F); Row(result, "ZXCVBNM", 2.2F, 185);
            Add(result, 188, ",", 9.2F, 185, 1); Add(result, 190, ".", 10.2F, 185, 1);
            Add(result, 191, "/", 11.2F, 185, 1); Add(result, 161, "Shift", 12.2F, 185, 2.8F);
            Add(result, 162, "Ctrl", 0, 193, 1.2F); Add(result, 91, "Win", 1.2F, 193, 1.2F);
            Add(result, 164, "Alt", 2.4F, 193, 1.2F); Add(result, 32, "Space", 3.6F, 193, 6.6F);
            Add(result, 165, "Alt", 10.2F, 193, 1.2F); Add(result, 92, "Win", 11.4F, 193, 1.2F);
            Add(result, 93, "Menu", 12.6F, 193, 1.2F); Add(result, 163, "Ctrl", 13.8F, 193, 1.2F);
            Add(result, 45, "Ins", 15.6F, 161, 1); Add(result, 36, "Home", 16.6F, 161, 1);
            Add(result, 33, "PgU", 17.6F, 161, 1); Add(result, 46, "Del", 15.6F, 169, 1);
            Add(result, 35, "End", 16.6F, 169, 1); Add(result, 34, "PgD", 17.6F, 169, 1);
            Add(result, 38, "Up", 16.6F, 185, 1); Add(result, 37, "Lt", 15.6F, 193, 1);
            Add(result, 40, "Dn", 16.6F, 193, 1); Add(result, 39, "Rt", 17.6F, 193, 1);
            Add(result, 144, "Num", 19.2F, 161, 1); Add(result, 111, "/", 20.2F, 161, 1);
            Add(result, 106, "*", 21.2F, 161, 1); Add(result, 109, "-", 22.2F, 161, 1);
            for (int row = 0; row < 3; row++)
                for (int col = 0; col < 3; col++)
                { int number = 7 - row * 3 + col; Add(result, 96 + number, number.ToString(), 19.2F + col, 169 + row * 8, 1); }
            Add(result, 107, "+", 22.2F, 169, 1, 15);
            Add(result, 256, "Ent", 22.2F, 185, 1, 15);
            Add(result, 96, "0", 19.2F, 193, 2); Add(result, 110, ".", 21.2F, 193, 1);
            return result;
        }

        private static void Row(List<PetKeyCap> result, string letters, float x, float y)
        { for (int index = 0; index < letters.Length; index++) Add(result, letters[index], letters[index].ToString(), x + index, y, 1); }

        private static void Add(List<PetKeyCap> result, int key, string label, float x, float y, float width, float height = 7F)
        { result.Add(new PetKeyCap(key, label, new RectangleF(10 + x * Unit, y, width * Unit - 1F, height - 1F))); }
    }
}
