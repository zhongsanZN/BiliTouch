using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace BiliTouch.Helpers;

public enum RichTextTokenKind
{
    Plain,
    Mention,
    Url,
    BiliId,
    Timestamp
}

/// <summary>
/// 富文本正文切分片段：统一识别 URL、b23 短链、裸 BV/av/cv/ep/ss 号、@提及 与可选时间锚点。
/// </summary>
public readonly record struct RichTextToken(
    RichTextTokenKind Kind,
    string Text,
    string Target,
    double TimestampSeconds = 0);

/// <summary>
/// 无 UI 依赖的纯文本链接 / 站内 ID / @提及 / 时间锚点词法切分器。
/// 优先级：URL（含 b23.tv / bilibili.com）> 裸站内 ID（BV/av/cv/ep/ss）> @提及（复用 MentionParser）> 时间锚点。
/// </summary>
public static class RichTextTokenParser
{
    private static readonly Regex LinkOrIdRegex = new(
        @"(?<url>(?:https?://|(?:www\.)?bilibili\.com/|b23\.tv/|b22\.top/|live\.bilibili\.com/|space\.bilibili\.com/|t\.bilibili\.com/)[^\s<>""'（）【】《》「」『』，。！？；：、\u3000]+)" +
        @"|(?<![0-9A-Za-z_/.])(?<bili>(?:BV[0-9A-Za-z]{10}|(?:av|cv|ep|ss)\d{1,12}))(?![0-9A-Za-z_])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TimestampRegex = new(
        @"(?<![\d:])(?:(?<h>[0-9]|1[0-9]|2[0-3])[:：])?(?<m>[0-5]?\d)[:：](?<s>[0-5]\d)(?![\d:])",
        RegexOptions.Compiled);

    /// <summary>将纯文本切分为有序非重叠的富文本片段列表。</summary>
    public static List<RichTextToken> Tokenize(
        string? text,
        bool enableLinks = true,
        bool enableMentions = true,
        bool enableTimestamps = false)
    {
        var result = new List<RichTextToken>();
        if (string.IsNullOrEmpty(text)) return result;

        if (!enableLinks)
        {
            AppendMentionsAndTimestamps(result, text, enableMentions, enableTimestamps);
            return result;
        }

        var lastIdx = 0;
        foreach (Match m in LinkOrIdRegex.Matches(text))
        {
            if (m.Index < lastIdx) continue;

            var urlGroup = m.Groups["url"];
            if (urlGroup.Success)
            {
                var raw = TrimTrailingUrlPunctuation(urlGroup.Value, out var trailing);
                if (raw.Length == 0) continue;

                if (m.Index > lastIdx)
                    AppendMentionsAndTimestamps(result, text.Substring(lastIdx, m.Index - lastIdx), enableMentions, enableTimestamps);

                var target = raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? raw
                    : "https://" + raw;
                result.Add(new RichTextToken(RichTextTokenKind.Url, raw, target));

                lastIdx = m.Index + raw.Length;
                _ = trailing;
                continue;
            }

            var biliGroup = m.Groups["bili"];
            if (biliGroup.Success)
            {
                if (m.Index > lastIdx)
                    AppendMentionsAndTimestamps(result, text.Substring(lastIdx, m.Index - lastIdx), enableMentions, enableTimestamps);

                var rawId = biliGroup.Value;
                var normalizedId = rawId.StartsWith("bv", StringComparison.OrdinalIgnoreCase)
                    ? "BV" + rawId[2..]
                    : rawId.ToLowerInvariant();
                result.Add(new RichTextToken(RichTextTokenKind.BiliId, rawId, normalizedId));
                lastIdx = m.Index + rawId.Length;
            }
        }

        if (lastIdx < text.Length)
            AppendMentionsAndTimestamps(result, text[lastIdx..], enableMentions, enableTimestamps);

        return result;
    }

    private static void AppendMentionsAndTimestamps(
        List<RichTextToken> output,
        string chunk,
        bool enableMentions,
        bool enableTimestamps)
    {
        if (string.IsNullOrEmpty(chunk)) return;

        if (enableMentions && chunk.Contains('@'))
        {
            foreach (var (segText, isMention) in MentionParser.Split(chunk))
            {
                if (string.IsNullOrEmpty(segText)) continue;
                if (isMention)
                {
                    var name = segText.Length > 1 && segText[0] == '@' ? segText[1..] : segText;
                    if (name.Length > 0)
                        output.Add(new RichTextToken(RichTextTokenKind.Mention, segText, name));
                    else
                        output.Add(new RichTextToken(RichTextTokenKind.Plain, segText, ""));
                }
                else
                {
                    AppendTimestampsOrPlain(output, segText, enableTimestamps);
                }
            }
            return;
        }

        AppendTimestampsOrPlain(output, chunk, enableTimestamps);
    }

    private static void AppendTimestampsOrPlain(List<RichTextToken> output, string chunk, bool enableTimestamps)
    {
        if (!enableTimestamps || (!chunk.Contains(':') && !chunk.Contains('：')))
        {
            output.Add(new RichTextToken(RichTextTokenKind.Plain, chunk, ""));
            return;
        }

        var lastIdx = 0;
        foreach (Match m in TimestampRegex.Matches(chunk))
        {
            if (m.Index > lastIdx)
                output.Add(new RichTextToken(RichTextTokenKind.Plain, chunk.Substring(lastIdx, m.Index - lastIdx), ""));

            var h = m.Groups["h"].Success ? int.Parse(m.Groups["h"].Value) : 0;
            var min = int.Parse(m.Groups["m"].Value);
            var sec = int.Parse(m.Groups["s"].Value);
            var total = h * 3600 + min * 60 + sec;
            output.Add(new RichTextToken(RichTextTokenKind.Timestamp, m.Value, total.ToString(), total));
            lastIdx = m.Index + m.Length;
        }
        if (lastIdx < chunk.Length)
            output.Add(new RichTextToken(RichTextTokenKind.Plain, chunk[lastIdx..], ""));
    }

    /// <summary>剥离 URL 末尾的句子标点，同时保留成对括号（如百科链接）。</summary>
    private static string TrimTrailingUrlPunctuation(string url, out string trailing)
    {
        var end = url.Length;
        while (end > 0)
        {
            var ch = url[end - 1];
            if (ch is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or '`' or ']' or '}' or '>')
            {
                end--;
                continue;
            }
            if (ch == ')')
            {
                var open = 0;
                var close = 0;
                for (var i = 0; i < end; i++)
                {
                    if (url[i] == '(') open++;
                    else if (url[i] == ')') close++;
                }
                if (close > open)
                {
                    end--;
                    continue;
                }
            }
            break;
        }
        trailing = end < url.Length ? url[end..] : "";
        return end > 0 ? url[..end] : "";
    }
}
