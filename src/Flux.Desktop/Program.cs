using Flux.Desktop.Localization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;

namespace Flux.Desktop;

internal static class Program
{
    private static string? _profile;
    internal static bool StartupDiagnostics { get; private set; }
    internal static string? ProfileFile(string name) => _profile == null ? null : Path.Combine(_profile, name);

    [STAThread]
    public static int Main(string[] args)
    {
        FileStream instance;
        try
        {
            string? profile = null;
            bool diagnostics = false;
            for (int i = 0; i < args.Length; ++i)
            {
                if (args[i] == "--startup-diagnostics" && !diagnostics) diagnostics = true;
                else if (args[i] == "--data-dir" && profile == null && i + 1 < args.Length)
                {
                    var path = args[++i];
                    if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) ||
                        path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal))
                        throw new ArgumentException();
                    profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                }
                else if (!(OperatingSystem.IsMacOS() && args[i].StartsWith("-psn_", StringComparison.Ordinal)))
                    throw new ArgumentException();
            }
            _profile = profile;
            StartupDiagnostics = diagnostics;

            // Never delete the lock file. Its lifetime spans all access to this profile.
            var directory = profile ?? Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "FLUX2");
            var lockPath = Path.Combine(directory, "nflux.lock");
            if (profile == null || OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (profile != null && (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
                new FileInfo(lockPath).LinkTarget != null)) throw new IOException();
            instance = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            Console.Error.WriteLine("Usage: nflux [--data-dir <absolute local path>] [--startup-diagnostics]");
            return 2;
        }
        catch (IOException ex)
        {
            Report(ex);
            Notify("nflux가 이미 실행 중이거나 저장소에 접근할 수 없습니다. 기존 앱이 있다면 종료한 뒤 다시 실행하세요.");
            return 2;
        }
        catch (UnauthorizedAccessException ex)
        {
            Report(ex);
            Notify("nflux의 데이터 저장소에 접근할 수 없습니다. 사용자 폴더 권한을 확인하세요.");
            return 2;
        }

        using (instance)
        {
            try
            {
                return BuildAvaloniaApp().StartWithClassicDesktopLifetime(Array.Empty<string>());
            }
            catch (Exception ex)
            {
                var timer = OperatingSystem.IsMacOS() ? NativeRenderTimerDiagnostic.Find(ex) : null;
                Report(ex, timer);
                if (timer != null && !StartupDiagnostics)
                    Notify(timer.Guidance(UiLocale.Instance.English), alreadyLocalized: true);
                else
                    Notify("nflux를 시작할 수 없습니다. 기존 저장 기록을 초기화하지 않았습니다.");
                return 1;
            }
        }
    }

    // Never stringify exceptions, frames, arguments or source locations.
    private static void Report(Exception error, NativeRenderTimerDiagnostic? timer = null)
    {
        if (!StartupDiagnostics) return;
        static bool Identifier(string name) => name.Length is > 0 and <= 100 &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        try
        {
            if (timer != null)
            {
                Console.Error.WriteLine($"NativeRenderTimerRegistrationCode={timer.CodeText}");
                Console.Error.WriteLine(timer.Guidance(english: false));
                Console.Error.WriteLine(timer.Guidance(english: true));
            }
            Exception? current = error;
            for (int depth = 0; current != null && depth < 5; ++depth, current = current.InnerException)
            {
                var type = current.GetType();
                Console.Error.WriteLine(Identifier(type.Name) && !type.Assembly.IsDynamic ? type.Name : "Exception");
                foreach (var frame in new StackTrace(current, false).GetFrames().Take(16))
                {
                    var method = frame.GetMethod();
                    if (method?.DeclaringType is not { } owner || owner.Assembly.IsDynamic ||
                        !Identifier(owner.Name)) continue;
                    var name = method.Name switch { ".ctor" => "ctor", ".cctor" => "cctor", _ => method.Name };
                    if (Identifier(name)) Console.Error.WriteLine($"  {owner.Name}.{name}");
                }
            }
        }
        catch { /* Diagnostics must not replace the startup error. */ }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect();
        return StartupDiagnostics ? builder : builder.LogToTrace();
    }

    private static void Notify(string message, bool alreadyLocalized = false)
    {
        if (StartupDiagnostics) return;
        if (!alreadyLocalized) message = UiLocale.T(message);
        if (OperatingSystem.IsWindows())
            MessageBoxW(IntPtr.Zero, message, "nflux", 0x00000040);
        else
            Console.Error.WriteLine(message);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
