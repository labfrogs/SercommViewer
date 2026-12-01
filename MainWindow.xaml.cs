using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace SercommViewer
{
    public partial class MainWindow : Window
    {
        private const int MaxFrameSize = 32 * 1024 * 1024;
        private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
        private readonly (string Name, Uri Url, Image Image, TextBlock Status)[] _feeds;
        private CancellationTokenSource? _streamCancellation;

        public MainWindow()
        {
            InitializeComponent();
            var cameraHost = "http://guest:letmein@71.237.78.177";
            const string streamPath = "/img/mjpeg.cgi";
            _feeds =
            [
                ("Camera 1", new Uri($"{cameraHost}:60201{streamPath}"), Camera1Image, Camera1Status),
                ("Camera 2", new Uri($"{cameraHost}:60202{streamPath}"), Camera2Image, Camera2Status),
                ("Camera 3", new Uri($"{cameraHost}:60203{streamPath}"), Camera3Image, Camera3Status),
                ("Camera 4", new Uri($"{cameraHost}:60204{streamPath}"), Camera4Image, Camera4Status),
                ("Camera 5", new Uri($"{cameraHost}:60205{streamPath}"), Camera5Image, Camera5Status),
                ("Camera 6", new Uri($"{cameraHost}:60206{streamPath}"), Camera6Image, Camera6Status),
                ("Camera 7", new Uri($"{cameraHost}:60207{streamPath}"), Camera7Image, Camera7Status),
                ("Camera 8", new Uri($"{cameraHost}:60208{streamPath}"), Camera8Image, Camera8Status)
            ];
        }

        private async void Connect_Click(object sender, RoutedEventArgs e)
        {
            StopCurrentStream();
            var cancellation = new CancellationTokenSource();
            _streamCancellation = cancellation;
            ConnectButton.IsEnabled = false;
            DisconnectButton.IsEnabled = true;
            StatusText.Text = "Connecting to all eight cameras...";

            var username = UsernameTextBox.Text;
            var password = PasswordInput.Password;
            foreach (var feed in _feeds)
            {
                feed.Image.Source = null;
                feed.Status.Text = "Connecting...";
            }

            try
            {
                await Task.WhenAll(_feeds.Select(feed => RunCameraAsync(feed, username, password, cancellation.Token)));
                if (!cancellation.IsCancellationRequested)
                {
                    StatusText.Text = "All camera streams have ended.";
                }
            }
            finally
            {
                if (ReferenceEquals(_streamCancellation, cancellation))
                {
                    _streamCancellation = null;
                    ConnectButton.IsEnabled = true;
                    DisconnectButton.IsEnabled = false;
                }
                cancellation.Dispose();
            }
        }

        private async Task RunCameraAsync(
            (string Name, Uri Url, Image Image, TextBlock Status) feed,
            string username,
            string password,
            CancellationToken cancellationToken)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, feed.Url);
                if (username.Length > 0 || password.Length > 0)
                {
                    var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                }

                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                var contentType = response.Content.Headers.ContentType;
                if (!string.Equals(contentType?.MediaType, "multipart/x-mixed-replace", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The URL did not return a multipart MJPEG stream.");
                }

                var boundary = contentType.Parameters
                    .FirstOrDefault(parameter => string.Equals(parameter.Name, "boundary", StringComparison.OrdinalIgnoreCase))?
                    .Value?.Trim('"');
                if (string.IsNullOrWhiteSpace(boundary))
                {
                    throw new InvalidDataException("The MJPEG response did not specify a multipart boundary.");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                feed.Status.Text = "Waiting for frames...";
                await ReadMjpegFramesAsync(stream, boundary, frame =>
                {
                    feed.Image.Source = DecodeFrame(frame);
                    feed.Status.Text = "Live";
                }, cancellationToken);
                feed.Status.Text = "Stream ended.";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                feed.Status.Text = "Disconnected";
            }
            catch (HttpRequestException exception)
            {
                feed.Status.Text = $"Request failed: {exception.Message}";
            }
            catch (IOException exception)
            {
                feed.Status.Text = $"Stream error: {exception.Message}";
            }
            catch (InvalidDataException exception)
            {
                feed.Status.Text = $"Invalid stream: {exception.Message}";
            }
            catch (FormatException exception)
            {
                feed.Status.Text = $"Invalid JPEG frame: {exception.Message}";
            }
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e)
        {
            StopCurrentStream();
            ConnectButton.IsEnabled = true;
            DisconnectButton.IsEnabled = false;
            StatusText.Text = "Disconnecting camera streams...";
        }

        private void StopCurrentStream()
        {
            _streamCancellation?.Cancel();
        }

        protected override void OnClosed(EventArgs e)
        {
            StopCurrentStream();
            _httpClient.Dispose();
            base.OnClosed(e);
        }

        private static BitmapImage DecodeFrame(byte[] frame)
        {
            using var frameStream = new MemoryStream(frame);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = frameStream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }

        private static async Task ReadMjpegFramesAsync(
            Stream responseStream,
            string boundary,
            Action<byte[]> onFrame,
            CancellationToken cancellationToken)
        {
            using var bufferedStream = new BufferedStream(responseStream, 64 * 1024);
            var delimiter = "--" + boundary;

            while (true)
            {
                var line = await ReadLineAsync(bufferedStream, cancellationToken);
                if (line is null)
                {
                    throw new IOException("The camera closed the MJPEG stream.");
                }

                if (line.Length == 0 || !line.StartsWith(delimiter, StringComparison.Ordinal))
                {
                    continue;
                }

                if (line.Equals(delimiter + "--", StringComparison.Ordinal))
                {
                    return;
                }

                int? contentLength = null;
                while (true)
                {
                    line = await ReadLineAsync(bufferedStream, cancellationToken);
                    if (line is null)
                    {
                        throw new IOException("The camera closed the stream while sending frame headers.");
                    }
                    if (line.Length == 0)
                    {
                        break;
                    }

                    var separator = line.IndexOf(':');
                    if (separator > 0 && line[..separator].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!int.TryParse(line[(separator + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLength) ||
                            parsedLength <= 0 || parsedLength > MaxFrameSize)
                        {
                            throw new InvalidDataException("The MJPEG frame has an invalid or oversized Content-Length.");
                        }

                        contentLength = parsedLength;
                    }
                }

                var frame = contentLength.HasValue
                    ? await ReadFrameAsync(bufferedStream, contentLength.Value, cancellationToken)
                    : await ReadJpegFrameAsync(bufferedStream, cancellationToken);
                if (frame.Length < 4 || frame[0] != 0xff || frame[1] != 0xd8 ||
                    frame[^2] != 0xff || frame[^1] != 0xd9)
                {
                    throw new InvalidDataException("The camera returned a frame that is not a complete JPEG image.");
                }

                onFrame(frame);
            }
        }

        private static async Task<byte[]> ReadFrameAsync(Stream stream, int length, CancellationToken cancellationToken)
        {
            var frame = new byte[length];
            await stream.ReadExactlyAsync(frame, cancellationToken);
            return frame;
        }

        private static async Task<byte[]> ReadJpegFrameAsync(Stream stream, CancellationToken cancellationToken)
        {
            using var frame = new MemoryStream();
            var singleByte = new byte[1];
            var previous = -1;

            while (frame.Length < MaxFrameSize)
            {
                var bytesRead = await stream.ReadAsync(singleByte, cancellationToken);
                if (bytesRead == 0)
                {
                    throw new IOException("The camera closed the stream while sending a JPEG frame.");
                }

                var current = singleByte[0];
                frame.WriteByte(current);
                if (previous == 0xff && current == 0xd9)
                {
                    return frame.ToArray();
                }
                previous = current;
            }

            throw new InvalidDataException("The MJPEG frame exceeded the 32 MB size limit.");
        }

        private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
        {
            using var line = new MemoryStream();
            var singleByte = new byte[1];

            while (line.Length <= 16 * 1024)
            {
                var bytesRead = await stream.ReadAsync(singleByte, cancellationToken);
                if (bytesRead == 0)
                {
                    return line.Length == 0 ? null : Encoding.ASCII.GetString(line.ToArray());
                }
                if (singleByte[0] == '\n')
                {
                    var bytes = line.ToArray();
                    var length = bytes.Length > 0 && bytes[^1] == '\r' ? bytes.Length - 1 : bytes.Length;
                    return Encoding.ASCII.GetString(bytes, 0, length);
                }

                line.WriteByte(singleByte[0]);
            }

            throw new InvalidDataException("An MJPEG multipart header line exceeded the 16 KB limit.");
        }
    }
}

