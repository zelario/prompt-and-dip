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

            // Clean, bold curved return arrow
            using var path = new GraphicsPath();
            path.AddLine(11.5f, 26.5f, 25.0f, 15.0f);
            path.AddLine(25.0f, 15.0f, 25.0f, 22.0f);
            // Outer arch starting horizontally from (25, 22)
            path.AddBezier(25.0f, 22.0f, 38.0f, 22.0f, 49.0f, 29.0f, 49.0f, 42.0f);
            // Rounded tail cap
            path.AddArc(41.0f, 38.0f, 8.0f, 8.0f, 0, 180);
            // Inner arch ending horizontally at (25, 31)
            path.AddBezier(41.0f, 42.0f, 41.0f, 33.0f, 34.0f, 31.0f, 25.0f, 31.0f);
            path.AddLine(25.0f, 31.0f, 25.0f, 38.0f);
            path.CloseFigure();

            using var brushWhite = new SolidBrush(Color.White);
            g.FillPath(brushWhite, path);

            // Smooth outline on the arrow
            using var penWhite = new Pen(Color.White, 1f) { LineJoin = LineJoin.Round };
            g.DrawPath(penWhite, path);

            IntPtr hIcon = bmp.GetHicon();
            return Icon.FromHandle(hIcon);
        }
    }
}
