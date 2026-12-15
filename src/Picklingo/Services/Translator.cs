using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Picklingo.Services;

/// <summary>
/// 翻译核心：优先 Bing 免费接口（质量好、无需注册），失败自动降级 MyMemory（零注册兜底）。
/// 会话参数（key/token/IG + cookie）随页面自动获取，过期自动刷新。
/// </summary>
internal static class Translator
{
    private const string BingHome = "https://cn.bing.com/translator";
    private const string BingApi = "https://cn.bing.com/ttranslatev3?isVertical=1&IID=translator.5024";
    // 注意：必须用 Chrome 标识，不能带 "Edg/"。Bing 现在对 Edge UA 的 /ttranslatev3 请求直接回 403
    // （空 body、不是接口故障），同一台机器同一套参数换 Chrome UA 即 200——2026-12-15 实测。
    private const string Ua =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly Regex ParamsRegex =
        new(@"params_AbusePreventionHelper\s*=\s*\[(\d+),""([^""]+)""", RegexOptions.Compiled);

    private static readonly Regex IgRegex =
        new(@"IG:""([0-9A-Fa-f]{32})""", RegexOptions.Compiled);

    private static string? _key;
    private static string? _token;
    private static string? _ig;
    private static DateTime _sessionUtc = DateTime.MinValue;
    private static readonly SemaphoreSlim SessionLock = new(1, 1);

    /// <summary>翻译文本；方向自动（含中文→译英，否则→译中）。</summary>
    public static async Task<string> TranslateAsync(string text, CancellationToken ct = default)
    {
        var (from, to) = DetectDirection(text);

        try
        {
            return await BingTranslateAsync(text, from, to, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Bing 不可用时降级到 MyMemory 兜底；但必须留一行日志，否则主力接口挂掉几周都没人知道
            // （只记异常类型/状态，不记文本内容）
            Logging.Log($"Bing 翻译失败，降级 MyMemory：{ex.GetType().Name}：{ex.Message}");
            return await MyMemoryTranslateAsync(text, from, to, ct);
        }
    }

    /// <summary>
    /// 语言方向：按“主体语言”判断——汉字数与英文单词数比较，中文为主译英、英文为主译中。
    /// 修复：旧规则“只要含一个汉字就译英”，导致一大段英文里夹个中文词时被误判成中文段落。
    /// </summary>
    public static (string From, string To) DetectDirection(string text)
    {
        int hanzi = 0;
        int latinWords = 0;
        bool inWord = false;
        foreach (var ch in text)
        {
            if (ch >= '\u4E00' && ch <= '\u9FFF')
            {
                hanzi++;
                inWord = false;
            }
            else if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z'))
            {
                if (!inWord)
                {
                    latinWords++;
                    inWord = true;
                }
            }
            else
            {
                inWord = false;
            }
        }

        bool chineseDominant = hanzi > 0 && hanzi >= latinWords;
        return chineseDominant ? ("zh-Hans", "en") : ("en", "zh-Hans");
    }

    // ---------------- Bing ----------------

    private static async Task<string> BingTranslateAsync(string text, string from, string to, CancellationToken ct)
    {
        await EnsureSessionAsync(forceRefresh: false, ct);
        try
        {
            return await DoBingRequestAsync(text, from, to, ct);
        }
        catch
        {
            // 会话可能已过期/参数变化：强制刷新一次再试
            await EnsureSessionAsync(forceRefresh: true, ct);
            return await DoBingRequestAsync(text, from, to, ct);
        }
    }

    private static async Task EnsureSessionAsync(bool forceRefresh, CancellationToken ct)
    {
        await SessionLock.WaitAsync(ct);
        try
        {
            bool fresh = DateTime.UtcNow - _sessionUtc < TimeSpan.FromMinutes(50);
            if (!forceRefresh && fresh && _key is not null && _token is not null && _ig is not null)
            {
                return;
            }

            string html = await Http.GetStringAsync(BingHome, ct);
            var m = ParamsRegex.Match(html);
            var ig = IgRegex.Match(html);
            if (!m.Success || !ig.Success)
            {
                throw new InvalidOperationException("Bing 页面参数提取失败（页面结构可能已变化）");
            }

            _key = m.Groups[1].Value;
            _token = m.Groups[2].Value;
            _ig = ig.Groups[1].Value;
            _sessionUtc = DateTime.UtcNow;
        }
        finally
        {
            SessionLock.Release();
        }
    }

    private static async Task<string> DoBingRequestAsync(string text, string from, string to, CancellationToken ct)
    {
        string url = $"{BingApi}&IG={_ig}";
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["fromLang"] = from,
            ["text"] = text,
            ["to"] = to,
            ["token"] = _token!,
            ["key"] = _key!,
        });

        using var resp = await Http.PostAsync(url, content, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Bing 返回 HTTP {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(body);
        string? result = doc.RootElement[0].GetProperty("translations")[0].GetProperty("text").GetString();
        if (string.IsNullOrEmpty(result))
        {
            throw new InvalidOperationException("Bing 返回了空译文");
        }

        return result;
    }

    // ---------------- MyMemory（兜底） ----------------

    /// <summary>MyMemory 免费接口单次查询上限（超过会被拒绝，且错误信息还会混在 200 响应里）。</summary>
    private const int MyMemoryMaxChunk = 500;

    /// <summary>
    /// MyMemory 兜底：单次最多 500 字符，超长文本按句子切成 ≤500 的块逐块翻译再拼接。
    /// </summary>
    private static async Task<string> MyMemoryTranslateAsync(string text, string from, string to, CancellationToken ct)
    {
        if (text.Length <= MyMemoryMaxChunk)
        {
            return await MyMemoryTranslateChunkAsync(text, from, to, ct);
        }

        var parts = new List<string>();
        foreach (var chunk in SplitIntoChunks(text, MyMemoryMaxChunk))
        {
            if (string.IsNullOrWhiteSpace(chunk))
            {
                continue;
            }

            string part = await MyMemoryTranslateChunkAsync(chunk, from, to, ct);
            parts.Add(part.Trim());
        }

        // 中文译文直接拼；英文译文用空格隔开，避免句子粘在一起
        string joined = string.Join(to == "en" ? " " : string.Empty, parts);
        if (string.IsNullOrWhiteSpace(joined))
        {
            throw new InvalidOperationException("MyMemory 返回了空译文");
        }

        return joined;
    }

    /// <summary>翻译单个 ≤500 字符的块；校验 MyMemory 的响应状态与错误文案。</summary>
    private static async Task<string> MyMemoryTranslateChunkAsync(string text, string from, string to, CancellationToken ct)
    {
        string pair = $"{MapLang(from)}|{MapLang(to)}";
        string url =
            $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair={Uri.EscapeDataString(pair)}";
        string body = await Http.GetStringAsync(url, ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        // MyMemory 失败也是 HTTP 200：错误信息（如 QUERY LENGTH LIMIT EXCEEDED / MYMEMORY WARNING）
        // 会直接出现在 responseData.translatedText 里，所以这里必须自己校验，不能当译文用。
        if (root.TryGetProperty("responseStatus", out var status))
        {
            bool ok = status.ValueKind switch
            {
                JsonValueKind.Number => status.TryGetInt32(out int code) && code == 200,
                JsonValueKind.String => status.GetString() == "200",
                _ => false,
            };
            if (!ok)
            {
                string detail = root.TryGetProperty("responseDetails", out var d) ? d.GetString() ?? string.Empty : string.Empty;
                Logging.Log($"MyMemory 返回异常状态：status={status} details={detail}");
                throw new InvalidOperationException("备用翻译源 MyMemory 暂不可用（可能今日免费额度已用完）");
            }
        }

        string? result = root.TryGetProperty("responseData", out var rd)
                         && rd.TryGetProperty("translatedText", out var tt)
            ? tt.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(result)
            || result.Contains("QUERY LENGTH LIMIT EXCEEDED", StringComparison.OrdinalIgnoreCase)
            || result.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("MyMemory 返回了空译文或错误提示");
        }

        return result;
    }

    /// <summary>
    /// 按 ≤maxLen 字符切块：优先在句末标点/换行处切（至少占块长 40%，避免切得太碎），
    /// 其次在空白处切（英文单词边界），都不行才硬切；不会把 emoji 等代理对从中间切开。
    /// </summary>
    private static IEnumerable<string> SplitIntoChunks(string text, int maxLen)
    {
        int pos = 0;
        while (pos < text.Length)
        {
            int remaining = text.Length - pos;
            if (remaining <= maxLen)
            {
                yield return text[pos..];
                yield break;
            }

            int len = maxLen;
            if (char.IsHighSurrogate(text[pos + len - 1]))
            {
                len--; // 别把代理对切成两半
            }

            int minCut = Math.Max(1, (int)(len * 0.4));
            int cut = -1;
            for (int i = len - 1; i >= minCut; i--)
            {
                if (IsSentenceEnd(text, pos + i))
                {
                    cut = i + 1;
                    break;
                }
            }

            if (cut < 0)
            {
                for (int i = len - 1; i >= minCut; i--)
                {
                    if (char.IsWhiteSpace(text[pos + i]))
                    {
                        cut = i + 1;
                        break;
                    }
                }
            }

            if (cut < 0)
            {
                cut = len;
            }

            yield return text.Substring(pos, cut);
            pos += cut;
        }
    }

    private static bool IsSentenceEnd(string text, int index)
    {
        char c = text[index];
        if (c is '。' or '！' or '？' or '；' or '\n')
        {
            return true;
        }

        if (c is '.' or '!' or '?' or ';')
        {
            // 英文句号/问号后通常跟空白或已到块尾，避免把 3.14、e.g. 之类从中间切开
            int next = index + 1;
            return next >= text.Length || char.IsWhiteSpace(text[next]);
        }

        return false;
    }

    /// <summary>MyMemory 使用的语言代码与 Bing 略有差异，做最小映射。</summary>
    private static string MapLang(string lang) => lang switch
    {
        "zh-Hans" => "zh-CN",
        _ => lang,
    };

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(Ua);
        client.DefaultRequestHeaders.Referrer = new Uri(BingHome);
        client.DefaultRequestHeaders.Add("Origin", "https://cn.bing.com");
        return client;
    }
}
