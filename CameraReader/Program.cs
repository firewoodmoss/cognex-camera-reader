namespace CameraReader;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new ReaderWindow(args.Contains("--publish-virtual-camera", StringComparer.Ordinal)));
    }
}
