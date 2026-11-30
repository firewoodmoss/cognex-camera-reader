namespace CameraReader;

internal sealed class CameraAddressStore(string filePath)
{
    private const string DefaultAddress = "192.168.0.40";

    public string Load()
    {
        try
        {
            string address = File.ReadAllText(filePath).Trim();
            return IsValid(address) ? address : DefaultAddress;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return DefaultAddress;
        }
    }

    public void Save(string value)
    {
        string address = value.Trim();
        if (!IsValid(address))
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        string temporaryFile = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryFile, address);
            File.Move(temporaryFile, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryFile))
                File.Delete(temporaryFile);
        }
    }

    private static bool IsValid(string address) => Uri.CheckHostName(address) != UriHostNameType.Unknown;
}
