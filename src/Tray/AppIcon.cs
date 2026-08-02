using System.Drawing;
using System.Reflection;

namespace NowPlaying.NET.Tray;

internal static class AppIcon
{
    private const string ResourceName = "NowPlaying.NET.Assets.NowPlaying.ico";

    public static Icon Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
        if (stream is null)
        {
            return (Icon)SystemIcons.Application.Clone();
        }

        using var icon = new Icon(stream);
        return (Icon)icon.Clone();
    }
}
