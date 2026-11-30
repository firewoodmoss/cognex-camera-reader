using System.Buffers.Binary;
using System.Net;

namespace CameraReader;

internal static class CognexFtp
{
    public static async Task<byte[]> ReadFrameAsync(
        string host, int port, string username, string password, CancellationToken cancellationToken)
    {
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || port is < 1 or > 65535)
            throw new ArgumentException("请输入有效的相机地址和 FTP 端口。");
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("请输入相机用户名。");

        var address = new UriBuilder(Uri.UriSchemeFtp, host, port, "image.bmp").Uri;
        // .NET's FTP client handles passive binary transfers without an additional package.
#pragma warning disable SYSLIB0014
        var request = (FtpWebRequest)WebRequest.Create(address);
#pragma warning restore SYSLIB0014
        request.Method = WebRequestMethods.Ftp.DownloadFile;
        request.Credentials = new NetworkCredential(username, password);
        request.Proxy = null;
        request.UseBinary = true;
        request.UsePassive = true;
        request.KeepAlive = false;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        CancellationToken token = deadline.Token;
        using CancellationTokenRegistration abort = token.Register(request.Abort);
        try
        {
            using var response = (FtpWebResponse)await request.GetResponseAsync().ConfigureAwait(false);
            using Stream stream = response.GetResponseStream();
            byte[] header = new byte[6];
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2));
            if (!header.AsSpan(0, 2).SequenceEqual("BM"u8) || length is < 54 or > 16 * 1024 * 1024)
                throw new InvalidDataException("FTP 返回的图像缺少有效的 BMP 文件头。");

            byte[] bmp = new byte[length];
            header.CopyTo(bmp, 0);
            await stream.ReadExactlyAsync(bmp.AsMemory(header.Length), token).ConfigureAwait(false);
            if (await stream.ReadAsync(header.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new InvalidDataException("FTP 图像数据超出 BMP 文件头声明的长度。");
            token.ThrowIfCancellationRequested();
            return bmp;
        }
        catch (Exception error) when (token.IsCancellationRequested &&
                                      error is WebException or IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("FTP 取图超时，请检查相机网络和 FTP 服务。", error);
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("FTP 返回的 BMP 数据不完整。", error);
        }
        catch (WebException error)
        {
            if (error.Response is FtpWebResponse { StatusCode: FtpStatusCode.NotLoggedIn } rejected)
            {
                rejected.Dispose();
                throw new UnauthorizedAccessException("FTP 登录失败，请核对相机账号、密码和 FTP 读取权限。", error);
            }
            throw new IOException($"FTP 取图失败（{host}:{port}）。{error.Message}", error);
        }
    }
}
