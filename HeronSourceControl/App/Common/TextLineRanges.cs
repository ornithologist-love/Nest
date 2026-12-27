namespace GitDeck.Common;

internal static class TextLineRanges
{
    internal static IEnumerable<Range> SplitLines(string text)
    {
        var start = 0;
        int newline;
        while ((newline = text.IndexOf('\n', start)) >= 0)
        {
            yield return start..newline;
            start = newline + 1;
        }
        yield return start..text.Length;
    }
}
