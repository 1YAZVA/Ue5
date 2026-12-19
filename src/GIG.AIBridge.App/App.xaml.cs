using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace GIG.AIBridge.App;

public partial class App : Application
{
    private static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GIG AI Bridge", "startup.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            WriteError("Ошибка запуска окна", ex);
            MessageBox.Show(
                $"Не удалось открыть главное окно приложения.\n\n{ex.Message}\n\nДиагностика: {LogPath}",
                "GIG AI BRIDGE — ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteError("Необработанная ошибка интерфейса", e.Exception);
        MessageBox.Show(
            $"Произошла ошибка приложения.\n\n{e.Exception.Message}\n\nДиагностика: {LogPath}",
            "GIG AI BRIDGE — ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Неизвестная ошибка CLR.");
        WriteError("Необработанная ошибка CLR", exception);
    }

    private static void WriteError(string title, Exception exception)
    {
        try
        {
            var directory = Path.GetDirectoryName(LogPath)!;
            Directory.CreateDirectory(directory);
            File.AppendAllText(LogPath,
                $"[{DateTimeOffset.Now:O}] {title}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Диагностическая запись не должна скрывать первоначальную ошибку приложения.
        }
    }
}
