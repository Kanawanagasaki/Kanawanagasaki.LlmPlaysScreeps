namespace Kanawanagasaki.LlmPlaysScreeps.App.Infrastructure;

public static class AppPaths
{
    public static string AppDirectory { get; } = AppContext.BaseDirectory;

    public static string OutputDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "output");
    public static string DefaultOutputPath => Path.Combine(OutputDirectory, "output.mp4");

    public static string CefCachePath { get; set; } = Path.Combine(AppContext.BaseDirectory, "cef-cache");

    public static string FfmpegDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "ffmpeg");

    public static void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(OutputDirectory);
        Directory.CreateDirectory(CefCachePath);
        Directory.CreateDirectory(FfmpegDirectory);
    }
}
