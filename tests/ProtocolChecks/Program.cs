using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class Program
{
    private static int _passed;
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
    private static async Task Run(string name, Func<Task> check)
    {
        await check();
        Console.WriteLine("PASS " + name);
        _passed++;
    }
    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
    private static object Empty => new { code = 200, data = Array.Empty<object>() };
    private static object Song(string level = "exhigh", int br = 320000, object? trial = null) => new
    {
        code = 200,
        data = new[] { new { id = 101L, url = "https://audio.fixture.invalid/song.flac", level, br, size = 12345L, freeTrialInfo = trial } }
    };
    private static Dictionary<string, string> Form(string text) => text.Split('&').Select(part => part.Split('=', 2))
        .ToDictionary(part => WebUtility.UrlDecode(part[0]), part => WebUtility.UrlDecode(part.Length == 2 ? part[1] : ""));
    private static string Header(HttpRequestMessage request, string name) => request.Headers.TryGetValues(name, out var values)
        ? string.Join("; ", values) : "";
    private static JsonDocument Eapi(HttpRequestMessage request, string text)
    {
        Check(request.RequestUri!.Host == "interfacepc.music.163.com", "wrong PC gateway");
        Check(Header(request, "User-Agent").Contains("NeteaseMusicDesktop/3.1.29.205117"), "wrong PC UA");
        var form = Form(text);
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes("e82ckenh8dichen8");
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        var bytes = Convert.FromHexString(form["params"]);
        var plain = Encoding.UTF8.GetString(aes.DecryptEcb(bytes, PaddingMode.PKCS7));
        var sections = plain.Split("-36cd479b6b5-");
        Check(sections.Length == 3, "bad EAPI envelope");
        string digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("nobody" + sections[0] + "use" + sections[1] + "md5forencrypt"))).ToLowerInvariant();
        Check(sections[2] == digest, "EAPI digest mismatch");
        return JsonDocument.Parse(sections[1]);
    }
    public static async Task<int> Main()
    {
        try
        {
            await Run("seven native v1 quality levels and encrypted PC identity", async () =>
            {
                foreach (var quality in Enum.GetValues<AudioQuality>())
                {
                    var handler = new Fake(async (request, body, ct) =>
                    {
                        using var payload = Eapi(request, body);
                        var root = payload.RootElement;
                        Check(root.GetProperty("level").GetString() == quality.ToApiLevel(), "quality level collapsed");
                        Check(root.GetProperty("ids").GetString() == "[101]", "song id missing");
                        Check(root.GetProperty("e_r").ValueKind == JsonValueKind.False, "encrypted response flag");
                        Check(root.GetProperty("encodeType").GetString() == (quality >= AudioQuality.Lossless ? "flac" : "mp3"), "wrong codec");
                        var header = root.GetProperty("header");
                        Check(header.GetProperty("os").GetString() == "pc", "os missing");
                        Check(header.GetProperty("appver").GetString() == "3.1.17.204416", "appver missing");
                        Check(header.GetProperty("osver").GetString() == "Microsoft-Windows-10-Professional-build-19045-64bit", "osver missing");
                        Check(header.GetProperty("channel").GetString() == "netease", "channel missing");
                        Check(header.GetProperty("requestId").GetString()!.Contains('_'), "request id missing");
                        await Task.CompletedTask;
                        return Json(Song(quality.ToApiLevel(), quality >= AudioQuality.Lossless ? 999000 : quality == AudioQuality.Standard ? 128000 : quality == AudioQuality.Higher ? 192000 : 320000));
                    });
                    using var client = new NeteaseApiClient(handler);
                    var result = await client.GetSongUrlAsync(101, quality);
                    Check(result.Level == quality.ToApiLevel() && handler.Calls == 1, "requested v1 result changed");
                }
            });
            await Run("classic bitrate fallback stays within requested class", async () =>
            {
                foreach (var (quality, calls) in new[] { (AudioQuality.Standard, 3), (AudioQuality.Higher, 4), (AudioQuality.ExHigh, 5), (AudioQuality.Lossless, 6) })
                {
                    var handler = new Fake((request, body, ct) => Task.FromResult(Json(Empty)));
                    using var client = new NeteaseApiClient(handler);
                    var result = await client.GetSongUrlAsync(101, quality);
                    Check(result.Url == null && handler.Calls == calls, "wrong bitrate retry count for " + quality);
                }
            });
            await Run("service downgrade is reported rather than relabelled", async () =>
            {
                var handler = new Fake((request, body, ct) => Task.FromResult(Json(Song("exhigh"))));
                using var client = new NeteaseApiClient(handler);
                var result = await client.GetSongUrlAsync(101, AudioQuality.Master);
                Check(result.Level == "exhigh" && handler.Calls == 1, "actual quality was replaced with requested quality");
            });
            await Run("preview stops immediately without lower-quality retries", async () =>
            {
                var handler = new Fake((request, body, ct) => Task.FromResult(Json(Song("standard", 128000, new { start = 0, end = 30 }))));
                using var client = new NeteaseApiClient(handler);
                var result = await client.GetSongUrlAsync(101, AudioQuality.Master);
                Check(result.Url == null && handler.Calls == 1, "preview returned or retried");
            });
            foreach (var code in new[] { 429, 460, 8821 })
            {
                await Run("service " + code + " stops retries", async () =>
                {
                    var handler = new Fake((request, body, ct) => Task.FromResult(Json(new { code })));
                    using var client = new NeteaseApiClient(handler);
                    bool threw = false;
                    try { await client.GetSongUrlAsync(101, AudioQuality.Master); } catch (HttpRequestException) { threw = true; }
                    Check(threw && handler.Calls == 1, "challenge swallowed/retried");
                });
            }
            await Run("HTTP 429 and network failure stop retries", async () =>
            {
                foreach (bool network in new[] { false, true })
                {
                    var handler = new Fake((request, body, ct) => network
                        ? Task.FromException<HttpResponseMessage>(new HttpRequestException("fixture connection failure"))
                        : Task.FromResult(Json(new { }, HttpStatusCode.TooManyRequests)));
                    using var client = new NeteaseApiClient(handler);
                    bool threw = false;
                    try { await client.GetSongUrlAsync(101, AudioQuality.Master); } catch (HttpRequestException) { threw = true; }
                    Check(threw && handler.Calls == 1, "transport failure retried");
                }
            });
            await Run("cancelled request never retries or populates cache", async () =>
            {
                using var cancellation = new CancellationTokenSource();
                var handler = new Fake((request, body, ct) => { cancellation.Cancel(); return Task.FromResult(Json(Song())); });
                using var client = new NeteaseApiClient(handler);
                bool threw = false;
                try { await client.GetSongUrlAsync(101, AudioQuality.ExHigh, cancellation.Token); } catch (OperationCanceledException) { threw = true; }
                Check(threw && handler.Calls == 1, "cancellation swallowed");
                await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                Check(handler.Calls == 2, "cancelled response cached");
            });
            await Run("QR type=3, isolated cookies, profile confirmation and consumed key", async () =>
            {
                int polls = 0, profiles = 0;
                var handler = new Fake((request, body, ct) =>
                {
                    string route = request.RequestUri!.AbsolutePath;
                    if (route == "/api/login/qrcode/unikey")
                    {
                        Check(Form(body)["type"] == "3" && !Form(body).ContainsKey("params"), "QR must use a plain type=3 form");
                        Check(Header(request, "User-Agent").Contains("NeteaseMusicDesktop"), "QR PC UA missing");
                        var response = Json(new { code = 200, data = new { unikey = "fixture/key+1" }, cookie = "MUSIC_U=qr-candidate; __csrf=qr-csrf" });
                        response.Headers.TryAddWithoutValidation("Set-Cookie", "deviceId=fixture-device; Path=/; HttpOnly");
                        return Task.FromResult(response);
                    }
                    if (route == "/api/login/qrcode/client/login")
                    {
                        polls++;
                        var form = Form(body);
                        Check(form["type"] == "3" && form["secureCaptcha"] == "" && form["key"] == "fixture/key+1", "wrong polling form");
                        Check(Header(request, "Cookie").Contains("MUSIC_U=qr-candidate"), "candidate cookie missing");
                        return Task.FromResult(Json(new { code = 803 }));
                    }
                    if (route == "/weapi/w/nuser/account/get")
                    {
                        profiles++;
                        Check(Header(request, "User-Agent").Contains("Edg/124"), "WEAPI UA missing");
                        Check(Header(request, "Cookie").Contains("qr-candidate"), "profile must use candidate");
                        return Task.FromResult(profiles == 1 ? Json(new { code = 200 }) : Json(new { code = 200, profile = new { userId = 42L, nickname = "fixture", vipType = 11 } }));
                    }
                    using var payload = Eapi(request, body);
                    var header = payload.RootElement.GetProperty("header");
                    if (polls == 0) Check(!header.TryGetProperty("MUSIC_U", out _), "QR cookie changed active session early");
                    else
                    {
                        Check(header.GetProperty("MUSIC_U").GetString() == "qr-candidate", "candidate session not adopted");
                        Check(header.GetProperty("deviceId").GetString() == "fixture-device", "host-only Set-Cookie was not shared with PC gateway");
                        Check(header.GetProperty("__csrf").GetString() == "qr-csrf", "csrf missing from encrypted header");
                    }
                    return Task.FromResult(Json(Song()));
                });
                using var client = new NeteaseApiClient(handler);
                string key = (await client.CreateQrKeyAsync())!;
                Check(NeteaseApiClient.GetQrLoginUrl(key).EndsWith("fixture%2Fkey%2B1"), "QR URL escaping");
                await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                var pending = await client.CheckQrStatusAsync(key);
                Check(pending.Code == 802 && !client.CurrentUser.IsLoggedIn, "803 was reported before profile confirmation");
                var confirmed = await client.CheckQrStatusAsync(key);
                Check(confirmed.Code == 803 && client.CurrentUser.UserId == 42 && polls == 1 && profiles == 2, "spent QR was polled again");
                await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                Check(handler.Calls == 6, "login did not invalidate URL cache");
                client.Logout();
                Check((await client.CheckQrStatusAsync(key)).Code == 800 && !client.CurrentUser.IsLoggedIn, "logout revived old QR");
            });
            await Run("new QR invalidates older key", async () =>
            {
                int keys = 0;
                var handler = new Fake((request, body, ct) => Task.FromResult(Json(new { code = 200, unikey = "key" + ++keys })));
                using var client = new NeteaseApiClient(handler);
                string old = (await client.CreateQrKeyAsync())!;
                await client.CreateQrKeyAsync();
                Check((await client.CheckQrStatusAsync(old)).Code == 800 && handler.Calls == 2, "old QR still polls");
            });
            Console.WriteLine($"{_passed} checks passed; all HTTP was handled in memory.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL " + error); return 1; }
    }
    private sealed class Fake(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return await send(request, body, cancellationToken);
        }
    }
}
