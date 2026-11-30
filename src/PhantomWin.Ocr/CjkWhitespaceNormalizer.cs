using System.Text;

namespace PhantomWin.Ocr;

/// <summary>
/// 中文 OCR 伪空格规范化器：
/// 精准去除中文汉字之间及中文标点周边的 OCR 伪空格，
/// 严格保留英文单词之间与中英边界的可读空格。
/// </summary>
public static class CjkWhitespaceNormalizer
{
    /// <summary>
    /// 按行规范化多行或单行 OCR 文本。
    /// </summary>
    public static string Normalize(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        string[] rawLines = rawText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var normalizedLines = new List<string>(rawLines.Length);

        foreach (string rawLine in rawLines)
        {
            string line = NormalizeSingleLine(rawLine);
            if (!string.IsNullOrEmpty(line))
            {
                normalizedLines.Add(line);
            }
        }

        return string.Join('\n', normalizedLines);
    }

    /// <summary>
    /// 规范化单行文本中的中文伪空格。
    /// </summary>
    public static string NormalizeSingleLine(string? rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return string.Empty;
        }

        // 先折叠连续空白为单个 ASCII 空格并去掉首尾空白。
        var collapsed = new List<Rune>(rawLine.Length);
        bool pendingSpace = false;

        foreach (Rune rune in rawLine.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (collapsed.Count > 0)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace)
            {
                collapsed.Add(new Rune(' '));
                pendingSpace = false;
            }

            collapsed.Add(rune);
        }

        if (collapsed.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(collapsed.Count);
        for (int i = 0; i < collapsed.Count; i++)
        {
            Rune current = collapsed[i];
            if (current.Value == ' ' && i > 0 && i + 1 < collapsed.Count)
            {
                Rune prev = collapsed[i - 1];
                Rune next = collapsed[i + 1];
                if (ShouldDropSpaceBetween(prev, next))
                {
                    continue;
                }
            }

            sb.Append(current.ToString());
        }

        return sb.ToString();
    }

    /// <summary>
    /// 判断两个相邻 <see cref="Rune"/> 之间的空格是否属于需要去除的中文 OCR 伪空格。
    /// </summary>
    internal static bool ShouldDropSpaceBetween(Rune prev, Rune next)
    {
        bool prevIsHanzi = IsCjkIdeographOrKana(prev);
        bool nextIsHanzi = IsCjkIdeographOrKana(next);

        if (prevIsHanzi && nextIsHanzi)
        {
            return true;
        }

        bool prevIsCjkPunct = IsCjkPunctuation(prev);
        bool nextIsCjkPunct = IsCjkPunctuation(next);

        if (prevIsCjkPunct && (nextIsHanzi || nextIsCjkPunct))
        {
            return true;
        }

        if (nextIsCjkPunct && (prevIsHanzi || prevIsCjkPunct))
        {
            return true;
        }

        // 中文标点紧邻英文/数字时亦去除冗余空格（例如："你好 ， World" -> "你好，World"；"测试（ OK ）" 仅在全角括号处紧贴），
        // 但英文/数字与汉字之间保持空格以确保中英边界可读性（例如："后台测试 PhantomWin 26100 中文"）。
        if (prevIsCjkPunct && !Rune.IsWhiteSpace(next))
        {
            return true;
        }

        if (nextIsCjkPunct && !Rune.IsWhiteSpace(prev))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// 识别包含汉字（含扩展区）及日韩假名在内的东亚字符。
    /// </summary>
    internal static bool IsCjkIdeographOrKana(Rune rune)
    {
        int cp = rune.Value;
        return (cp >= 0x4E00 && cp <= 0x9FFF)   // CJK Unified Ideographs
            || (cp >= 0x3400 && cp <= 0x4DBF)   // CJK Extension A
            || (cp >= 0x20000 && cp <= 0x2FA1F) // CJK Extension B-F / Compat Supplement
            || (cp >= 0xF900 && cp <= 0xFAFF)   // CJK Compatibility Ideographs
            || (cp >= 0x2E80 && cp <= 0x2FDF)   // CJK Radicals / Kangxi
            || (cp >= 0x3040 && cp <= 0x30FF);  // Hiragana / Katakana
    }

    /// <summary>
    /// 识别中文全角标点与常用东亚排版符号。
    /// </summary>
    internal static bool IsCjkPunctuation(Rune rune)
    {
        int cp = rune.Value;
        return (cp >= 0x3000 && cp <= 0x303F)   // CJK Symbols and Punctuation (、。〈〉《》「」『』【】)
            || (cp >= 0xFF01 && cp <= 0xFF60)   // Fullwidth ASCII Punctuation (！＂＃...（），．：；？)
            || cp == 0x2018 || cp == 0x2019     // ‘ ’
            || cp == 0x201C || cp == 0x201D     // “ ”
            || cp == 0x2026                     // …
            || cp == 0x2014;                    // —
    }
}
