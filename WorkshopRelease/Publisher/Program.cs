using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace WorkshopPublisher;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList([Out] uint[] processList, uint capacity);
    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    [STAThread]
    public static int Main(string[] args)
    {
        bool gui = args.Length == 0 || args[0] == "gui";
        try
        {
            if (gui && GetConsoleProcessList(new uint[2], 2) == 1) FreeConsole();
            if (!gui) Console.OutputEncoding = new UTF8Encoding(false);
            if (args.Length > 0 && args[0] is "--help" or "-h" or "help")
            {
                Console.WriteLine(Cli.Help);
                return 0;
            }
            SteamInstallation.Configure();
            using var publisher = new Publisher(FindRoot());
            if (!gui) return Cli.RunAsync(publisher, args).GetAwaiter().GetResult();
            if (args.Length > 1 && (args.Length != 2 || args[1] != "--offline"))
                throw new ArgumentException("Usage: WorkshopPublisher gui [--offline]");
            // The accelerated WPF surface can stay white on multi-display gaming
            // desktops even while the controls respond. Keep this local to our UI.
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            var app = new Application();
            return app.Run(new MainWindow(publisher, args.Contains("--offline")));
        }
        catch (Exception error)
        {
            if (gui) MessageBox.Show(error.Message, "Workshop Publisher", MessageBoxButton.OK, MessageBoxImage.Error);
            else Console.Error.WriteLine("Workshop Publisher: " + error.Message);
            return 1;
        }
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        if (File.Exists(Path.Combine(dir.FullName, "ReleaseMods.json"))) return dir.FullName;
        // Allow running directly from Publisher/bin/{configuration}/{target}/win-x64.
        var project = dir.Parent?.Parent?.Parent?.Parent;
        if (project?.Name == "Publisher" && project.Parent != null && File.Exists(Path.Combine(project.FullName, "WorkshopPublisher.csproj")))
            return project.Parent.FullName;
        throw new FileNotFoundException("Keep WorkshopPublisher.exe next to ReleaseMods.json in WorkshopRelease.");
    }
}
