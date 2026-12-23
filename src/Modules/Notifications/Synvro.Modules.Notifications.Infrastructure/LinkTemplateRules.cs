using System.Text.RegularExpressions;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>
/// The extra rule for templates that carry a one-time link (FR-NTF-003, AS-NTF-10). Whoever can save such a template must not be able to have the link sent to another server, by an element
/// that loads or posts it, or by text a mail program would join with it into one address. It is an allow-list: only what is listed here passes. Because the only template syntax allowed is a
/// plain <c>{{ name }}</c>, the source checked here has the same shape as the message that is sent.
/// </summary>
public static partial class LinkTemplateRules
{
    // Stands for {{ link }} while checking. A template containing it is refused.
    private const char Link = '\u0001';

    public static bool Applies(string key) => key is TemplateKeys.Verification or TemplateKeys.Reset or TemplateKeys.Enrollment or TemplateKeys.UnitInvitation;

    /// <summary>Reasons the content is refused; empty when it is acceptable or the key carries no link.</summary>
    public static IReadOnlyList<string> Check(string key, TemplateContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var errors = new List<string>();
        if (Applies(key))
        {
            CheckPart("subject", content.Subject, errors);
            CheckPart("bodyHtml", content.BodyHtml, errors);
            CheckPart("bodyText", content.BodyText, errors);
        }

        return errors;
    }

    private static void CheckPart(string part, string? source, List<string> errors)
    {
        if (string.IsNullOrEmpty(source))
        {
            return;
        }

        void Refuse(string reason) => errors.Add($"{part}: {reason}");
        if (source.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
        {
            Refuse("control characters are not allowed in a template with a one-time link.");
            return;
        }

        if (WrittenAddress().IsMatch(source))
        {
            Refuse("a written address is not allowed in a template with a one-time link.");
        }

        if (OtherReference().IsMatch(source))
        {
            Refuse("only the character references &amp;, &nbsp; and &copy; are allowed in a template with a one-time link.");
        }

        // Every output is a plain {{ name }}; afterwards no template syntax may be left, so nothing can hide, move or rewrite the link.
        var text = PlainOutput().Replace(source, m => m.Groups[1].Value == "link" ? Link.ToString() : "x");
        if (text.Contains("{{", StringComparison.Ordinal) || text.Contains("}}", StringComparison.Ordinal) || text.Contains("{%", StringComparison.Ordinal) || text.Contains("%}", StringComparison.Ordinal))
        {
            Refuse("only a plain {{ name }} is allowed in a template with a one-time link: no tag, filter, literal or trimming dash.");
            return;
        }

        if (part == "subject" && text.Contains(Link, StringComparison.Ordinal))
        {
            Refuse("the subject must not contain the link.");
            return;
        }

        if (part == "bodyHtml")
        {
            // The one anchor form and the bare allowed elements, taken out in a single pass so that what is left can never join into another one. A block element separates words in the
            // message; an inline one does not.
            text = AllowedElement().Replace(text, m => m.Groups["block"].Success ? " " : string.Empty);
            if (text.Contains('<', StringComparison.Ordinal))
            {
                Refuse("only the elements p, br, a, strong, em, b, i, ul, ol, li, h1, h2, h3, div and span are allowed, without attributes, except <a href=\"{{ link }}\">.");
                return;
            }
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == Link && !(Separates(text, i - 1) && Separates(text, i + 1)))
            {
                Refuse("{{ link }} must stand alone: only spaces, line ends or block elements may touch it.");
                return;
            }
        }
    }

    // ASCII white space only: other space-like characters do not reliably end an address.
    private static bool Separates(string text, int index) => index < 0 || index >= text.Length || text[index] is ' ' or '\r' or '\n' or '\t';

    [GeneratedRegex(@"://|//|www\.|mailto:", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex WrittenAddress();

    [GeneratedRegex(@"&(?!(?:amp|nbsp|copy);)(?:#|[A-Za-z][A-Za-z0-9]*;)", RegexOptions.None, matchTimeoutMilliseconds: 200)]
    private static partial Regex OtherReference();

    [GeneratedRegex(@"\{\{[ \t]*([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)[ \t]*\}\}", RegexOptions.None, matchTimeoutMilliseconds: 200)]
    private static partial Regex PlainOutput();

    [GeneratedRegex("<a href=\"\u0001\">|(?<block></?(?:p|br|ul|ol|li|h1|h2|h3|div)[ ]?/?>)|</?(?:a|strong|em|b|i|span)>", RegexOptions.None, matchTimeoutMilliseconds: 200)]
    private static partial Regex AllowedElement();
}
