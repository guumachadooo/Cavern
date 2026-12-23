#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Cavernize.Logic.Media;

/// <summary>
/// Pure portable parser for LRC, Enhanced LRC (&lt;mm:ss.xx&gt; word timings), SRT, TTML XML, and plain text lyrics.
/// </summary>
public static partial class MultiFormatLyricsParser {
    [GeneratedRegex(@"^\[offset\s*:\s*([+-]?\d+)\s*\]$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex OffsetTagRegex();

    [GeneratedRegex(@"^\[(?:ar|ti|al|au|by|length|re|ve|tool|id|offset)\s*:[^\]]*\]$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled)]
    private static partial Regex LineTimestampRegex();

    [GeneratedRegex(@"<(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?>", RegexOptions.Compiled)]
    private static partial Regex WordTimestampRegex();

    [GeneratedRegex(@"^\s*(?:(\d{1,2}):)?(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(?:(\d{1,2}):)?(\d{2}):(\d{2})[,.](\d{1,3})", RegexOptions.Compiled)]
    private static partial Regex SrtTimingLineRegex();

    static readonly Regex HtmlTagStripRegexInstance = new(
        @"<[^<>]+>",
        RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(100));

    private static Regex HtmlTagStripRegex() => HtmlTagStripRegexInstance;

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    static readonly Regex TtmlParagraphRegex = new(
        @"<p\b([^>]*)>([\s\S]*?)</p>",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(150));

    static readonly Regex TtmlAttrRegex = new(
        @"\b(begin|end|dur)\s*=\s*(?:""([^""]*)""|'([^']*)')",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(100));

    static readonly Regex TtmlLeafSpanRegex = new(
        @"<span\b([^>]*)>([^<]*)</span>",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(100));

    static readonly Regex TtmlBrRegex = new(
        @"<br\s*/?>",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(100));

    /// <summary>Parses <paramref name="rawText"/> into a structured <see cref="LyricsDocument"/>.</summary>
    /// <param name="rawText">Raw lyrics content.</param>
    /// <param name="formatHint">Optional format hint (e.g. "lrc", "elrc", "srt", "ttml", "plain").</param>
    public static LyricsDocument Parse(string rawText, string? formatHint = null) {
        if (string.IsNullOrWhiteSpace(rawText)) {
            return new LyricsDocument(LyricsFormat.None, Array.Empty<LyricsLine>(), rawText, IsSynced: false);
        }

        string normalized = rawText.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        string hint = (formatHint ?? string.Empty).Trim().ToLowerInvariant();

        if (hint is "ttml" or "xml" ||
            (normalized.Contains("<p", StringComparison.OrdinalIgnoreCase) &&
             normalized.Contains("begin=", StringComparison.OrdinalIgnoreCase))) {
            if (TryParseTtml(normalized, rawText, out LyricsDocument ttmlDoc)) {
                return ttmlDoc;
            }
        }

        if (hint is "srt" or "vtt" || normalized.Contains("-->", StringComparison.Ordinal)) {
            if (TryParseSrt(normalized, rawText, out LyricsDocument srtDoc)) {
                return srtDoc;
            }
        }

        if (hint is not "plain" and not "txt") {
            if (TryParseLrc(normalized, rawText, out LyricsDocument lrcDoc)) {
                return lrcDoc;
            }
        }

        return ParsePlain(normalized, rawText);
    }

    static bool TryParseTtml(string normalized, string rawText, out LyricsDocument document) {
        document = default!;
        try {
            XmlReaderSettings settings = new() {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024
            };
            using StringReader stringReader = new(normalized);
            using XmlReader reader = XmlReader.Create(stringReader, settings);
            XDocument xml = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            List<LyricsLine> lines = new();

            foreach (XElement p in xml.Descendants().Where(el => el.Name.LocalName.Equals("p", StringComparison.OrdinalIgnoreCase))) {
                string? beginAttr = p.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("begin", StringComparison.OrdinalIgnoreCase))?.Value;
                if (!TryParseClockTimestamp(beginAttr, out TimeSpan start)) {
                    continue;
                }

                TimeSpan? end = ParseTtmlEndTimestamp(p, start);

                List<LyricsWordTiming> words = new();
                StringBuilder textBuilder = new();
                ExtractTtmlElementContent(p, words, textBuilder);

                string lineText = MultiSpaceRegex().Replace(textBuilder.ToString().Trim(), " ");
                if (string.IsNullOrWhiteSpace(lineText)) {
                    continue;
                }

                lines.Add(new LyricsLine(
                    start,
                    end,
                    lineText,
                    words.Count > 0 ? words : null));
            }

            if (lines.Count == 0) {
                return false;
            }

            lines.Sort(static (a, b) => a.Timestamp.CompareTo(b.Timestamp));
            document = new LyricsDocument(LyricsFormat.Ttml, lines, rawText, IsSynced: true);
            return true;
        } catch (XmlException) {
            if (!normalized.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) &&
                !normalized.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase)) {
                return TryParseTtmlRegexFallback(normalized, rawText, out document);
            }
            return false;
        } catch {
            return false;
        }
    }

    static bool TryParseTtmlRegexFallback(string normalized, string rawText, out LyricsDocument document) {
        document = default!;
        try {
            List<LyricsLine> lines = new();
            foreach (Match pMatch in TtmlParagraphRegex.Matches(normalized)) {
                if (!TryParseTtmlAttributes(pMatch.Groups[1].Value, out TimeSpan start, out TimeSpan? end)) {
                    continue;
                }

                string inner = pMatch.Groups[2].Value;
                List<LyricsWordTiming> words = new();
                foreach (Match spanMatch in TtmlLeafSpanRegex.Matches(inner)) {
                    if (!TryParseTtmlAttributes(spanMatch.Groups[1].Value, out TimeSpan wordTs, out TimeSpan? wordEnd)) {
                        continue;
                    }
                    string wordText = WebUtility.HtmlDecode(spanMatch.Groups[2].Value).Trim();
                    if (!string.IsNullOrEmpty(wordText)) {
                        words.Add(new LyricsWordTiming(wordTs, wordText, wordEnd));
                    }
                }

                string withoutBr = TtmlBrRegex.Replace(inner, " ");
                string stripped = HtmlTagStripRegex().Replace(withoutBr, string.Empty);
                string lineText = MultiSpaceRegex().Replace(WebUtility.HtmlDecode(stripped).Trim(), " ");
                if (string.IsNullOrWhiteSpace(lineText)) {
                    continue;
                }

                lines.Add(new LyricsLine(
                    start,
                    end,
                    lineText,
                    words.Count > 0 ? words : null));
            }

            if (lines.Count == 0) {
                return false;
            }

            lines.Sort(static (a, b) => a.Timestamp.CompareTo(b.Timestamp));
            document = new LyricsDocument(LyricsFormat.Ttml, lines, rawText, IsSynced: true);
            return true;
        } catch {
            return false;
        }
    }

    static bool TryParseTtmlAttributes(string attrText, out TimeSpan start, out TimeSpan? end) {
        start = TimeSpan.Zero;
        end = null;
        string? beginRaw = null;
        string? endRaw = null;
        string? durRaw = null;

        foreach (Match m in TtmlAttrRegex.Matches(attrText)) {
            string name = m.Groups[1].Value;
            string val = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            if (name.Equals("begin", StringComparison.OrdinalIgnoreCase)) {
                beginRaw ??= val;
            } else if (name.Equals("end", StringComparison.OrdinalIgnoreCase)) {
                endRaw ??= val;
            } else if (name.Equals("dur", StringComparison.OrdinalIgnoreCase)) {
                durRaw ??= val;
            }
        }

        if (!TryParseClockTimestamp(beginRaw, out start)) {
            return false;
        }
        if (TryParseClockTimestamp(endRaw, out TimeSpan parsedEnd) && parsedEnd > start) {
            end = parsedEnd;
        } else if (TryParseClockTimestamp(durRaw, out TimeSpan parsedDur) && parsedDur > TimeSpan.Zero) {
            end = start + parsedDur;
        }
        return true;
    }

    static TimeSpan? ParseTtmlEndTimestamp(XElement element, TimeSpan start) {
        string? endAttr = element.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("end", StringComparison.OrdinalIgnoreCase))?.Value;
        string? durAttr = element.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("dur", StringComparison.OrdinalIgnoreCase))?.Value;
        if (TryParseClockTimestamp(endAttr, out TimeSpan parsedEnd) && parsedEnd > start) {
            return parsedEnd;
        }
        if (TryParseClockTimestamp(durAttr, out TimeSpan parsedDur) && parsedDur > TimeSpan.Zero) {
            return start + parsedDur;
        }
        return null;
    }

    static void ExtractTtmlElementContent(XElement element, List<LyricsWordTiming> words, StringBuilder textBuilder) {
        Stack<XNode> stack = new();
        for (XNode? child = element.LastNode; child is not null; child = child.PreviousNode) {
            stack.Push(child);
        }

        while (stack.Count > 0) {
            XNode node = stack.Pop();
            if (node is XText textNode) {
                textBuilder.Append(textNode.Value);
            } else if (node is XElement child) {
                if (child.Name.LocalName.Equals("br", StringComparison.OrdinalIgnoreCase)) {
                    textBuilder.Append(' ');
                    continue;
                }

                if (child.Name.LocalName.Equals("span", StringComparison.OrdinalIgnoreCase)) {
                    bool hasNestedSpan = child.Descendants().Any(d => d.Name.LocalName.Equals("span", StringComparison.OrdinalIgnoreCase));
                    if (!hasNestedSpan) {
                        string? spanBeginAttr = child.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("begin", StringComparison.OrdinalIgnoreCase))?.Value;
                        if (TryParseClockTimestamp(spanBeginAttr, out TimeSpan wordTs)) {
                            string spanText = child.Value.Trim();
                            if (!string.IsNullOrEmpty(spanText)) {
                                TimeSpan? wordEnd = ParseTtmlEndTimestamp(child, wordTs);
                                words.Add(new LyricsWordTiming(wordTs, spanText, wordEnd));
                            }
                            textBuilder.Append(child.Value);
                            continue;
                        }
                    }
                }

                for (XNode? grandChild = child.LastNode; grandChild is not null; grandChild = grandChild.PreviousNode) {
                    stack.Push(grandChild);
                }
            }
        }
    }

    static bool TryParseSrt(string normalized, string rawText, out LyricsDocument document) {
        document = default!;
        string[] blocks = Regex.Split(normalized, @"\n\s*\n");
        List<LyricsLine> lines = new();

        foreach (string block in blocks) {
            string[] blockLines = block.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (blockLines.Length == 0) {
                continue;
            }

            int timingIdx = -1;
            Match timingMatch = Match.Empty;
            for (int i = 0; i < Math.Min(2, blockLines.Length); i++) {
                Match m = SrtTimingLineRegex().Match(blockLines[i]);
                if (m.Success) {
                    timingIdx = i;
                    timingMatch = m;
                    break;
                }
            }

            if (timingIdx < 0) {
                continue;
            }

            TimeSpan start = ParseSrtSide(timingMatch, 1);
            TimeSpan end = ParseSrtSide(timingMatch, 5);
            StringBuilder textSb = new();
            for (int i = timingIdx + 1; i < blockLines.Length; i++) {
                string cleaned = HtmlTagStripRegex().Replace(blockLines[i], string.Empty).Trim();
                if (string.IsNullOrEmpty(cleaned)) {
                    continue;
                }
                if (textSb.Length > 0) {
                    textSb.Append(' ');
                }
                textSb.Append(cleaned);
            }

            string text = textSb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(text)) {
                continue;
            }

            lines.Add(new LyricsLine(
                start,
                end > start ? end : null,
                text));
        }

        if (lines.Count == 0) {
            return false;
        }

        lines.Sort(static (a, b) => a.Timestamp.CompareTo(b.Timestamp));
        document = new LyricsDocument(LyricsFormat.Srt, lines, rawText, IsSynced: true);
        return true;
    }

    static bool TryParseLrc(string normalized, string rawText, out LyricsDocument document) {
        document = default!;
        string[] rawLines = normalized.Split('\n');
        List<LyricsLine> synced = new();
        double offsetMs = 0.0;
        bool hasWordTimings = false;

        foreach (string rawLine in rawLines) {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) {
                continue;
            }

            Match offMatch = OffsetTagRegex().Match(line);
            if (offMatch.Success) {
                if (double.TryParse(offMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedOffset) &&
                    double.IsFinite(parsedOffset)) {
                    offsetMs = Math.Clamp(parsedOffset, -86_400_000.0, 86_400_000.0);
                }
                continue;
            }

            if (MetaTagRegex().IsMatch(line)) {
                continue;
            }

            MatchCollection lineMatches = LineTimestampRegex().Matches(line);
            if (lineMatches.Count == 0) {
                continue;
            }

            int lastEnd = lineMatches[^1].Index + lineMatches[^1].Length;
            string body = LineTimestampRegex().Replace(line[lastEnd..], string.Empty).Trim();
            List<LyricsWordTiming>? wordTimings = ParseEnhancedWords(body, offsetMs, out string cleanText);
            if (wordTimings != null && wordTimings.Count > 0) {
                hasWordTimings = true;
            }

            foreach (Match m in lineMatches) {
                if (!TryParseMinSecGroups(m, out TimeSpan baseTs)) {
                    continue;
                }

                TimeSpan adjusted = ShiftByOffset(baseTs, offsetMs);
                synced.Add(new LyricsLine(
                    adjusted,
                    null,
                    cleanText,
                    wordTimings is { Count: > 0 } ? wordTimings : null));
            }
        }

        if (synced.Count == 0) {
            return false;
        }

        synced.Sort(static (a, b) => a.Timestamp.CompareTo(b.Timestamp));
        LyricsFormat format = hasWordTimings ? LyricsFormat.EnhancedLrc : LyricsFormat.Lrc;
        document = new LyricsDocument(format, synced, rawText, IsSynced: true);
        return true;
    }

    static List<LyricsWordTiming>? ParseEnhancedWords(string body, double offsetMs, out string cleanText) {
        MatchCollection wordMatches = WordTimestampRegex().Matches(body);
        if (wordMatches.Count == 0) {
            cleanText = body;
            return null;
        }

        List<LyricsWordTiming> words = new(wordMatches.Count);
        StringBuilder cleanSb = new(body.Length);
        if (wordMatches[0].Index > 0) {
            cleanSb.Append(body[..wordMatches[0].Index]);
        }

        for (int i = 0; i < wordMatches.Count; i++) {
            Match m = wordMatches[i];
            int segStart = m.Index + m.Length;
            int segEnd = i + 1 < wordMatches.Count ? wordMatches[i + 1].Index : body.Length;
            string rawSeg = body[segStart..segEnd];
            cleanSb.Append(rawSeg);

            string wordText = rawSeg.Trim();
            if (!string.IsNullOrEmpty(wordText) && TryParseMinSecGroups(m, out TimeSpan wordTs)) {
                words.Add(new LyricsWordTiming(ShiftByOffset(wordTs, offsetMs), wordText));
            }
        }

        cleanText = MultiSpaceRegex().Replace(cleanSb.ToString().Trim(), " ");
        return words.Count > 0 ? words : null;
    }

    static LyricsDocument ParsePlain(string normalized, string rawText) {
        string[] rawLines = normalized.Split('\n');
        List<LyricsLine> lines = new(rawLines.Length);
        foreach (string line in rawLines) {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || MetaTagRegex().IsMatch(trimmed) || OffsetTagRegex().IsMatch(trimmed)) {
                continue;
            }
            lines.Add(new LyricsLine(TimeSpan.Zero, null, trimmed));
        }

        if (lines.Count == 0) {
            return new LyricsDocument(LyricsFormat.None, Array.Empty<LyricsLine>(), rawText, IsSynced: false);
        }

        return new LyricsDocument(LyricsFormat.Plain, lines, rawText, IsSynced: false);
    }

    static TimeSpan ParseSrtSide(Match m, int groupOffset) {
        int hours = m.Groups[groupOffset].Success ? int.Parse(m.Groups[groupOffset].Value, CultureInfo.InvariantCulture) : 0;
        int minutes = int.Parse(m.Groups[groupOffset + 1].Value, CultureInfo.InvariantCulture);
        int seconds = int.Parse(m.Groups[groupOffset + 2].Value, CultureInfo.InvariantCulture);
        string msStr = m.Groups[groupOffset + 3].Value;
        int ms = int.Parse(msStr.PadRight(3, '0')[..3], CultureInfo.InvariantCulture);
        return new TimeSpan(0, hours, minutes, seconds, ms);
    }

    static bool TryParseMinSecGroups(Match m, out TimeSpan timestamp) {
        timestamp = TimeSpan.Zero;
        if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mins) ||
            !int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs)) {
            return false;
        }

        double fracSec = 0.0;
        if (m.Groups[3].Success) {
            string fracStr = m.Groups[3].Value;
            if (double.TryParse(fracStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out double fVal)) {
                fracSec = fVal / Math.Pow(10.0, fracStr.Length);
            }
        }

        double totalSec = mins * 60.0 + secs + fracSec;
        timestamp = TimeSpan.FromSeconds(Math.Max(0.0, totalSec));
        return true;
    }

    static bool TryParseClockTimestamp(string? raw, out TimeSpan timestamp) {
        timestamp = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw)) {
            return false;
        }

        string s = raw.Trim();
        if (s.EndsWith("ms", StringComparison.OrdinalIgnoreCase) &&
            double.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double msVal) &&
            msVal >= 0) {
            timestamp = TimeSpan.FromMilliseconds(msVal);
            return true;
        }

        if (s.EndsWith('s') &&
            double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sVal) &&
            sVal >= 0) {
            timestamp = TimeSpan.FromSeconds(sVal);
            return true;
        }

        string[] parts = s.Split(':');
        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m3) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec3)) {
            timestamp = TimeSpan.FromSeconds(Math.Max(0.0, h * 3600.0 + m3 * 60.0 + sec3));
            return true;
        }

        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m2) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec2)) {
            timestamp = TimeSpan.FromSeconds(Math.Max(0.0, m2 * 60.0 + sec2));
            return true;
        }

        if (parts.Length == 1 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec1) &&
            sec1 >= 0) {
            timestamp = TimeSpan.FromSeconds(sec1);
            return true;
        }

        return false;
    }

    static TimeSpan ShiftByOffset(TimeSpan baseTs, double offsetMs) {
        if (!double.IsFinite(offsetMs) || Math.Abs(offsetMs) < 0.001) {
            return baseTs;
        }
        double clampedOffset = Math.Clamp(offsetMs, -86_400_000.0, 86_400_000.0);
        double maxMs = TimeSpan.MaxValue.TotalMilliseconds - 1000.0;
        double ms = Math.Clamp(baseTs.TotalMilliseconds + clampedOffset, 0.0, maxMs);
        return TimeSpan.FromMilliseconds(ms);
    }
}
