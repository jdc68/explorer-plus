using System.Windows;
using System.Windows.Media;
using ExplorerPlus.App.Services;

namespace ExplorerPlus.App.Views;

public static class Motion
{
    // tier 2 is a real GPU: no motion over remote desktop
    public static bool IsOn => AppSettings.Current.Animations && SystemParameters.ClientAreaAnimation && RenderCapability.Tier >> 16 >= 2;
}
