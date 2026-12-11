using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace EM.Windows.Fixture;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is not [var scenario, var lease] || !File.Exists(lease))
            return;
        var app = new Application
        {
            ShutdownMode = scenario == "background" ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnLastWindowClose
        };
        var closingForCleanup = false;
        var deadline = DateTimeOffset.UtcNow.AddMinutes(1);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) =>
        {
            if (File.Exists(lease) && DateTimeOffset.UtcNow < deadline)
                return;
            closingForCleanup = true;
            foreach (Window window in app.Windows.Cast<Window>().ToArray())
                window.Close();
            app.Shutdown();
        };
        timer.Start();
        var main = CreateWindow("EM lifecycle test");
        if (scenario == "minimized")
            main.WindowState = WindowState.Minimized;
        if (scenario == "modal")
            main.Closing += (_, request) =>
            {
                if (closingForCleanup)
                    return;
                request.Cancel = true;
                main.Dispatcher.BeginInvoke(() =>
                {
                    var prompt = CreateWindow("EM test confirmation");
                    prompt.Owner = main;
                    prompt.ShowDialog();
                });
            };
        main.Show();
        if (scenario == "multiple")
            CreateWindow("EM lifecycle test — second window").Show();
        app.Run();
    }

    private static Window CreateWindow(string title) => new()
    {
        Title = title, Width = 330, Height = 130, ShowInTaskbar = true, ShowActivated = false,
        Content = new TextBlock { Text = title, Margin = new Thickness(18), VerticalAlignment = VerticalAlignment.Center }
    };
}
