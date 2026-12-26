using System;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace VSCodeFocusNotifier
{
    public static class IconHelper
    {
        private const string IconResourceName = "VSCodeFocusNotifier.icon.ico";

        public static Icon CreateAppIcon()
        {
            return LoadEmbeddedIcon(SystemInformation.IconSize);
        }

        public static Icon CreateTrayIcon()
        {
            return LoadEmbeddedIcon(SystemInformation.SmallIconSize);
        }

        private static Icon LoadEmbeddedIcon(Size desiredSize)
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(IconResourceName);
            if (stream == null)
            {
                return (Icon)SystemIcons.Application.Clone();
            }

            return new Icon(stream, desiredSize);
        }
    }
}
