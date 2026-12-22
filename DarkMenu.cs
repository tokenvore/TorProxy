using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace TorUploadTray
{
    internal sealed class DarkMenuColorTable : ProfessionalColorTable
    {
        private static readonly Color Back = Color.FromArgb(44, 44, 44);
        private static readonly Color Border = Color.FromArgb(62, 62, 62);
        private static readonly Color Hover = Color.FromArgb(53, 53, 53);
        private static readonly Color Pressed = Color.FromArgb(62, 62, 62);

        public override Color ToolStripDropDownBackground { get { return Back; } }
        public override Color ImageMarginGradientBegin { get { return Back; } }
        public override Color ImageMarginGradientMiddle { get { return Back; } }
        public override Color ImageMarginGradientEnd { get { return Back; } }
        public override Color ImageMarginRevealedGradientBegin { get { return Back; } }
        public override Color ImageMarginRevealedGradientMiddle { get { return Back; } }
        public override Color ImageMarginRevealedGradientEnd { get { return Back; } }
        public override Color MenuBorder { get { return Border; } }
        public override Color MenuItemBorder { get { return Border; } }
        public override Color MenuItemSelected { get { return Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Hover; } }
        public override Color MenuItemPressedGradientBegin { get { return Pressed; } }
        public override Color MenuItemPressedGradientEnd { get { return Pressed; } }
        public override Color SeparatorDark { get { return Border; } }
        public override Color SeparatorLight { get { return Border; } }
        public override Color CheckBackground { get { return Back; } }
        public override Color CheckSelectedBackground { get { return Hover; } }
        public override Color CheckPressedBackground { get { return Pressed; } }
    }

    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkMenuColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            Color back = Color.FromArgb(44, 44, 44);
            if (e.Item.Enabled && e.Item.Selected) back = Color.FromArgb(53, 53, 53);
            using (SolidBrush b = new SolidBrush(back))
            {
                e.Graphics.FillRectangle(b, new Rectangle(0, 0, e.Item.Width, e.Item.Height));
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Color.White : Color.FromArgb(145, 145, 145);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (Pen p = new Pen(Color.FromArgb(62, 62, 62)))
            {
                e.Graphics.DrawLine(p, 10, y, e.Item.Width - 10, y);
            }
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle r = e.ImageRectangle;
            if (r.Width <= 0 || r.Height <= 0) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen p = new Pen(Color.White, 2f))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                Point[] pts = new Point[3];
                pts[0] = new Point(r.Left + 3, r.Top + r.Height / 2);
                pts[1] = new Point(r.Left + r.Width / 2 - 1, r.Bottom - 4);
                pts[2] = new Point(r.Right - 2, r.Top + 4);
                e.Graphics.DrawLines(p, pts);
            }
        }
    }
}
