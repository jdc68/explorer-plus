using System.Windows.Interop;
using System.Windows.Threading;

namespace ExplorerPlus.App.Services;

public static class RenderWarmUp
{
    private static volatile Dispatcher? _dispatcher;

    // the first WPF window waits over 100 ms for the render thread, so it starts while the theme and App.xaml load
    public static void Start()
    {
        var thread = new Thread(() =>
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            using var window = new HwndSource(new HwndSourceParameters("Explorer+ warm-up") { WindowStyle = 0, ParentWindow = new IntPtr(-3) });
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Render warm-up" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    // once a window of the app's own keeps the render thread alive
    public static void Stop() => _dispatcher?.BeginInvokeShutdown(DispatcherPriority.Normal);
}
