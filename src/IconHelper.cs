using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace VSCodeFocusNotifier
{
    public static class IconHelper
    {
        public static Icon CreateAppIcon()
        {
            using var bmp = new Bitmap(64, 64);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // VS Code Blue Circle (#007ACC)
            using var brushBlue = new SolidBrush(Color.FromArgb(0, 122, 204));
            g.FillEllipse(brushBlue, 2, 2, 60, 60);

            // Subtle dark-blue outer border ring
            using var penBorder = new Pen(Color.FromArgb(0, 95, 160), 2f);
            g.DrawEllipse(penBorder, 2, 2, 60, 60);

            // Clean, bold white back / return arrow (retroceder)
            PointF[] arrowPoints = new PointF[]
            {
                new PointF(17f, 32f), // Tip pointing left
                new PointF(31f, 18f), // Top wing
                new PointF(31f, 26f), // Top inner shoulder
                new PointF(47f, 26f), // Top right stem
                new PointF(47f, 38f), // Bottom right stem
                new PointF(31f, 38f), // Bottom inner shoulder
                new PointF(31f, 46f)  // Bottom wing
            };

            using var brushWhite = new SolidBrush(Color.White);
            g.FillPolygon(brushWhite, arrowPoints);

            // Smooth outline on the arrow
            using var penWhite = new Pen(Color.White, 1f) { LineJoin = LineJoin.Round };
            g.DrawPolygon(penWhite, arrowPoints);

            IntPtr hIcon = bmp.GetHicon();
            return Icon.FromHandle(hIcon);
        }
    }
}
