namespace Translator.ChipsChallenge;

/// <summary>Converts the supplied WinHelp file; no prepared help content is embedded.</summary>
public static class SupportedChipsHelp
{
    public static byte[] Convert(ReadOnlySpan<byte> original)
    {
        try
        {
            return HtmlHelpWriter.Build(WinHelpReader.Read(original.ToArray()));
        }
        catch (Exception error) when (error is OverflowException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Invalid WinHelp file: a record is outside its declared bounds.", error);
        }
    }

    /// <summary>Converts WinHelp to a static HTML site for hosts without an HTML Help viewer:
    /// the CHM's html/, images/ and keywords/ files plus an index.html that opens the contents
    /// topic (and lists every topic for browsers that ignore the redirect).
    /// Keys are relative paths with forward slashes.</summary>
    public static IReadOnlyDictionary<string, byte[]> ConvertToSite(ReadOnlySpan<byte> original)
    {
        try
        {
            var document = WinHelpReader.Read(original.ToArray());
            var files = HtmlHelpWriter.Files(document, out string title, out string defaultFile);
            var site = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in files)
            {
                if (key.StartsWith("/html/", StringComparison.Ordinal) && key.Length > 6 || key.StartsWith("/images/", StringComparison.Ordinal) && key.Length > 8 || key.StartsWith("/keywords/", StringComparison.Ordinal) && key.Length > 10)
                {
                    site[key[1..]] = value;
                }
            }

            string encoded = System.Net.WebUtility.HtmlEncode(title);
            string contents = string.Concat(document.Topics.Select(t => "<LI><A href=\"html/" + WinHelpReader.TopicFile(t.Number) + "\">" + System.Net.WebUtility.HtmlEncode(t.Title) + "</A></LI>\n"));
            site["index.html"] = System.Text.Encoding.UTF8.GetBytes("<!DOCTYPE HTML><HTML><HEAD><META http-equiv=\"Content-Type\" content=\"text/html; charset=utf-8\"><TITLE>" + encoded + "</TITLE><META http-equiv=\"refresh\" content=\"0;url=" + defaultFile + "\"></HEAD><BODY>\n<H1>" + encoded + "</H1>\n<P><A href=\"" + defaultFile + "\">Contents</A></P>\n<UL>\n" + contents + "</UL></BODY></HTML>");
            return site;
        }
        catch (Exception error) when (error is OverflowException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Invalid WinHelp file: a record is outside its declared bounds.", error);
        }
    }
}
