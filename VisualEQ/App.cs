using System;
using System.IO;
using System.Linq;
using VisualEQ.ConverterCore;
using VisualEQ.Settings;
using VisualEQ.Views;
using static System.Console;

namespace VisualEQ
{
    internal class App
    {
        // %APPDATA%\VisualEQ\crash.log — appended on any unhandled exception. Keeps a
        // durable trace even when the console window is torn down with the process
        // (native crash, hard fault) so post-mortem debugging doesn't depend on catching
        // stdout live.
        static readonly string CrashLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VisualEQ", "crash.log");

        static void LogCrash(string origin, Exception ex)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath));
                var msg = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {origin}\n{ex}\n\n";
                File.AppendAllText(CrashLogPath, msg);
                Console.Error.WriteLine(msg);
            }
            catch (Exception logEx)
            {
                Console.Error.WriteLine($"[LogCrash] failed to write to {CrashLogPath}: {logEx.Message}");
            }
        }

        static void Main(string[] args)
        {
            // Catch-alls for exceptions the try/catch below won't see — anything thrown
            // from OpenTK render/update callbacks or ThreadPool continuations bypasses the
            // main-thread frame. Log to file so the user can share the trace after a crash.
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                LogCrash("UnhandledException", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "unknown"));
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                LogCrash("UnobservedTaskException", e.Exception);
                e.SetObserved();
            };

            try
            {
                var settings = SettingsManager.Load();
                Console.WriteLine($"Settings loaded from {SettingsManager.SettingsPath}");
                Console.WriteLine($"Crash log: {CrashLogPath}");

                var controller = new Controller(settings);
                controller.Engine.Controller = controller;

                // --list-models is a diagnostic path that never opens the window.
                if (args.Length >= 2 && args[1].ToLower() == "--list-models")
                {
                    ListAvailableModels(args[0], controller.Assets);
                    return;
                }

                // With a zone name argument, preserve the legacy load-and-go flow so
                // load_zone.bat and any existing scripts keep working.
                if (args.Length >= 1)
                {
                    string zoneName = args[0];
                    string modelName = args.Length >= 2 ? args[1] : null;

                    Console.WriteLine($"Loading {zoneName}");

                    controller.LoadZone(zoneName);
                    controller.LoadDefaultCharacterForZone(zoneName);
                    if (modelName != null)
                        controller.LoadCharacter(zoneName, modelName);
                    controller.LoadZoneSpawnsSync(zoneName);
                    controller.LoadZonePointsSync(zoneName);
                    controller.LoadDoorsSync(zoneName);
                    controller.LoadAreasSync(zoneName);
                }
                else
                {
                    Console.WriteLine("No zone specified — opening main menu.");
                }

                // MainMenuView renders while no zone is loaded; SidebarView takes over when
                // a zone loads and consolidates the old Status/Teleport/ModelEditor windows
                // into a pinned left panel with collapsible sections.
                controller.AddView(new MainMenuView(controller));
                controller.AddView(new SidebarView(controller));
                // F1 cheat sheet. Registered here (not by Controller) so the
                // reference lives on Controller.HelpView for the F1 hotkey to
                // reach. Widget self-gates on Visible so registering it always
                // is safe — one branch per frame when hidden.
                var helpView = new HelpView(controller);
                controller.AddView(helpView);
                controller.HelpView = helpView;

                controller.Start();
                // Unreachable in practice: EngineCore.OnClosing / OnUnload calls
                // Process.Kill before Run() returns. Kept as a defensive fallthrough.
            }
            catch (Exception ex)
            {
                LogCrash("Main try/catch", ex);
                Console.WriteLine($"Error starting application: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
        }

        static void ListAvailableModels(string zoneName, ClientAssets assets)
        {
            foreach (var archive in assets.ModelsFor(zoneName).GroupBy(x => x.Value, x => x.Key)
                .OrderBy(x => assets.IsOwn(x.Key, zoneName) ? 0 : 1).ThenBy(x => x.Key))
                WriteLine($"{archive.Key}: {string.Join(" ", archive.OrderBy(x => x))}");

            WriteLine("\nTo put one of them in the zone: dotnet run <zone_name> <model_name>");
        }
    }
}
