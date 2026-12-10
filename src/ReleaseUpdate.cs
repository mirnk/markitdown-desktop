using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace MarkItDownDesktop
{
    internal sealed class ReleaseInfo
    {
        internal Version Version;
        internal Uri Download;
        internal long Length;
        internal string Sha256;
    }

    internal sealed class UpdateJob
    {
        public int ParentId { get; set; }
        public long ParentStarted { get; set; }
        public string Target { get; set; }
        public string Version { get; set; }
        public string Sha256 { get; set; }
        public long Length { get; set; }
    }

    internal static partial class ReleaseUpdate
    {
        private const string Repository = "mirnk/markitdown-desktop";
        private const string StagePrefix = "MarkItDownDesktop.Update-";
        private const string Payload = "release.exe";
        private const string Helper = "apply.exe";
        private const string JobFile = "update.json";
        private static readonly Regex TagPattern = new Regex(@"^v[0-9]+\.[0-9]+\.[0-9]+$", RegexOptions.CultureInvariant);
        private static readonly Regex DigestPattern = new Regex(@"^[a-f0-9]{64}$", RegexOptions.CultureInvariant);

        private static HttpClient NewClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarkItDownDesktop/" + Program.Version);
            client.Timeout = Timeout.InfiniteTimeSpan;
            return client;
        }

        internal static async Task<ReleaseInfo> CheckAsync(CancellationToken stop)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
            using (var client = NewClient())
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
                var response = await client.GetAsync("https://api.github.com/repos/" + Repository + "/releases/latest",
                    deadline.Token).ConfigureAwait(false);
                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.NotFound)
                        return null;
                    response.EnsureSuccessStatusCode();
                    string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return ReadRelease(json, Version.Parse(Program.Version), Program.Portable);
                }
            }
        }

        internal static ReleaseInfo ReadRelease(string json, Version installed, bool portable)
        {
            var reader = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
            var release = reader.Deserialize<Dictionary<string, object>>(json);
            string tag = Value(release, "tag_name");
            Version target;
            if (!TagPattern.IsMatch(tag) || !Version.TryParse(tag.Substring(1), out target)
                || Value(release, "draft").Equals("True", StringComparison.OrdinalIgnoreCase)
                || Value(release, "prerelease").Equals("True", StringComparison.OrdinalIgnoreCase)
                || target <= installed)
                return null;

            string edition = portable ? "portable" : "setup";
            string filename = "MarkItDown-Desktop-" + target + "-" + edition + "-win-x64.exe";
            string expected = "https://github.com/" + Repository + "/releases/download/" + tag + "/" + filename;
            object rawAssets;
            var assets = release.TryGetValue("assets", out rawAssets) ? rawAssets as System.Collections.IEnumerable : null;
            if (assets != null)
            {
                foreach (object raw in assets)
                {
                    var asset = raw as Dictionary<string, object>;
                    if (asset == null || Value(asset, "name") != filename || Value(asset, "state") != "uploaded"
                        || Value(asset, "browser_download_url") != expected)
                        continue;
                    string digest = Value(asset, "digest");
                    long length;
                    if (digest.StartsWith("sha256:", StringComparison.Ordinal)
                        && DigestPattern.IsMatch(digest.Substring(7))
                        && Int64.TryParse(Value(asset, "size"), NumberStyles.None, CultureInfo.InvariantCulture, out length)
                        && length > 0)
                    {
                        return new ReleaseInfo
                        {
                            Version = target, Download = new Uri(expected), Length = length, Sha256 = digest.Substring(7)
                        };
                    }
                }
            }
            throw new InvalidDataException("В выпуске " + tag + " нет проверяемого файла для этой версии программы.");
        }

        private static string Value(Dictionary<string, object> values, string name)
        {
            object value;
            return values.TryGetValue(name, out value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
        }

        internal static async Task<ReleaseInfo> CheckDailyAsync()
        {
            string stamp = Path.Combine(Program.DataDirectory, "update-check.txt");
            try
            {
                if (File.Exists(stamp) && DateTime.UtcNow - File.GetLastWriteTimeUtc(stamp) < TimeSpan.FromDays(1))
                    return null;
                Directory.CreateDirectory(Program.DataDirectory);
                File.WriteAllText(stamp, Program.Version);
                return await CheckAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch { return null; } // The program also works when GitHub is unreachable.
        }

        internal static async Task StartAsync(ReleaseInfo release, IProgress<double> progress, CancellationToken stop)
        {
            string id = Guid.NewGuid().ToString("N");
            string stage = StagePath(id);
            Directory.CreateDirectory(stage);
            try
            {
                await DownloadAsync(release, Path.Combine(stage, Payload), progress, stop).ConfigureAwait(false);
                await Task.Run(() =>
                {
                    string app = Assembly.GetExecutingAssembly().Location;
                    string helper = Path.Combine(stage, Helper);
                    File.Copy(app, helper);
                    using (var parent = Process.GetCurrentProcess())
                    {
                        var job = new UpdateJob
                        {
                            ParentId = parent.Id, ParentStarted = parent.StartTime.ToUniversalTime().Ticks,
                            Target = app, Version = release.Version.ToString(), Length = release.Length, Sha256 = release.Sha256
                        };
                        File.WriteAllText(Path.Combine(stage, JobFile), new JavaScriptSerializer().Serialize(job),
                            new UTF8Encoding(false));
                    }
                    stop.ThrowIfCancellationRequested();
                    using (Process.Start(new ProcessStartInfo
                    {
                        FileName = helper, Arguments = "--apply-release", WorkingDirectory = stage, UseShellExecute = false
                    })) { }
                }, stop).ConfigureAwait(false);
            }
            catch
            {
                CleanStage(stage);
                throw;
            }
        }

        private static async Task DownloadAsync(ReleaseInfo release, string destination, IProgress<double> progress, CancellationToken stop)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
            using (var client = NewClient())
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(5));
                CancellationToken cancel = deadline.Token;
                using (var response = await OpenDownload(client, release.Download, cancel).ConfigureAwait(false))
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                using (var sha = SHA256.Create())
                {
                    long total = 0;
                    var buffer = new byte[65536];
                    using (cancel.Register(() => input.Dispose()))
                    {
                        int count;
                        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancel).ConfigureAwait(false)) != 0)
                        {
                            total += count;
                            if (total > release.Length)
                                throw new InvalidDataException("Размер загрузки отличается от опубликованного.");
                            await output.WriteAsync(buffer, 0, count, cancel).ConfigureAwait(false);
                            sha.TransformBlock(buffer, 0, count, buffer, 0);
                            progress.Report(100.0 * total / release.Length);
                        }
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    if (total != release.Length || Hex(sha.Hash) != release.Sha256)
                        throw new InvalidDataException("Контрольная сумма файла обновления не совпала.");
                    await output.FlushAsync(cancel).ConfigureAwait(false);
                }
            }
        }

        private static async Task<HttpResponseMessage> OpenDownload(HttpClient client, Uri uri, CancellationToken stop)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return response;
                using (response)
                {
                    int status = (int)response.StatusCode;
                    if (status != 301 && status != 302 && status != 303 && status != 307 && status != 308)
                        response.EnsureSuccessStatusCode();
                    Uri redirect = response.Headers.Location;
                    if (redirect == null || !redirect.IsAbsoluteUri || redirect.Scheme != Uri.UriSchemeHttps
                        || !redirect.IsDefaultPort || redirect.UserInfo.Length != 0
                        || (redirect.Host != "release-assets.githubusercontent.com"
                            && redirect.Host != "objects.githubusercontent.com"
                            && redirect.Host != "github-releases.githubusercontent.com"))
                        throw new InvalidDataException("GitHub вернул неожиданный адрес загрузки.");
                    uri = redirect;
                }
            }
            throw new IOException("Слишком много перенаправлений при загрузке обновления.");
        }

        private static string Hex(byte[] value)
        {
            return BitConverter.ToString(value).Replace("-", "").ToLowerInvariant();
        }

        private static string StagePath(string id)
        {
            return Path.Combine(Path.GetTempPath(), StagePrefix + id);
        }

        private static void CleanStage(string stage)
        {
            try
            {
                foreach (string file in new[] { JobFile, Payload, Helper })
                    File.Delete(Path.Combine(stage, file));
                Directory.Delete(stage, false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
