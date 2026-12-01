using System.Net.Mail;
using System.Text.RegularExpressions;

namespace LombardAPI_NEW.Shared
{
    /// <summary>
    /// Builds and validates notification recipients dynamically from request / AD data.
    /// No user-specific addresses are stored here; the mail domain comes from configuration
    /// (EmailSettings:EmailDomain).
    /// </summary>
    public class EmailRecipientResolver
    {
        // Employee / NT IDs: letters, digits, dot, underscore, hyphen. Anything else
        // (quotes, spaces, CR/LF, '@', ';', '$', '`') is rejected so the value can be safely
        // used both in an email address and in PowerShell command templates.
        private static readonly Regex EmployeeIdPattern =
            new(@"^[A-Za-z0-9._-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

        // Owner strings look like: "AKASH GOWDA /EXT/IT/ICICILOMBARD/BLR (ILOM35124)"
        // or, for Cloud, "Display Name (owner@domain)". Capture the LAST (...) group.
        private static readonly Regex TrailingParenthesesPattern =
            new(@"\(([^()]*)\)\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

        private readonly string _emailDomain;
        private readonly ILogger<EmailRecipientResolver>? _logger;

        public EmailRecipientResolver(IConfiguration config, ILogger<EmailRecipientResolver>? logger = null)
        {
            _logger = logger;

            var domain = config["EmailSettings:EmailDomain"]?.Trim().TrimStart('@');

            if (string.IsNullOrWhiteSpace(domain) || domain.Any(c => char.IsWhiteSpace(c) || c == '@'))
                throw new InvalidOperationException("Configuration 'EmailSettings:EmailDomain' is missing or invalid.");

            _emailDomain = domain.ToLowerInvariant();
        }

        public static bool IsValidEmployeeId(string? value) =>
            !string.IsNullOrWhiteSpace(value) && EmployeeIdPattern.IsMatch(value.Trim());

        /// <summary>Splits a comma separated list of employee IDs, trimming and de-duplicating (case-insensitive).</summary>
        public static List<string> SplitEmployeeIds(string? empIds) =>
            (empIds ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>Builds "{employeeId}@{configured domain}" after validating the ID. Returns null when invalid.</summary>
        public string? BuildEmailFromEmployeeId(string? employeeId)
        {
            if (!IsValidEmployeeId(employeeId))
            {
                _logger?.LogWarning("Recipient rejected: employee ID failed validation.");
                return null;
            }

            string? email = NormalizeAllowedEmail($"{employeeId!.Trim()}@{_emailDomain}");

            // Audit the recipient decision (no address is logged: PII / CWE-117).
            if (email == null)
                _logger?.LogWarning("Recipient rejected: built address is not in the allowed mail domain.");
            else
                _logger?.LogDebug("Recipient address built from employee ID.");

            return email;
        }

        /// <summary>
        /// Resolves the DL owner email address(es) from the owner string. Mail is always sent to
        /// the configured domain (EmailSettings:EmailDomain), the only domain SMTP is set up for,
        /// whatever domain the directory returns:
        /// "NAME (ILOM35124)"                → ILOM35124@{domain}
        /// "NAME (ILOM35124@ilgicltd.com)"   → ILOM35124@{domain}   (any domain is replaced)
        /// Multiple owners separated by commas inside the brackets are supported.
        /// The ID is validated (letters, digits, '.', '_', '-'), so no other address can be built.
        /// </summary>
        public List<string> ResolveOwnerEmails(string? dlOwner)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(dlOwner))
                return result;

            var match = TrailingParenthesesPattern.Match(dlOwner);
            if (!match.Success)
                return result;

            foreach (var token in match.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // Keep only the ID: "ILOM35124@ilgicltd.com" → "ILOM35124", then add the configured domain.
                int at = token.IndexOf('@');
                string id = at >= 0 ? token[..at].Trim() : token;
                string? email = BuildEmailFromEmployeeId(id);

                // Audit the owner-recipient decision (no address is logged: PII / CWE-117).
                if (email == null)
                    _logger?.LogWarning("DL owner recipient rejected: not a valid address in the allowed mail domain.");

                if (email != null && !result.Contains(email, StringComparer.OrdinalIgnoreCase))
                    result.Add(email);
            }

            return result;
        }

        /// <summary>Owner display name without the trailing "(ID)" part.</summary>
        public static string GetOwnerDisplayName(string? dlOwner)
        {
            if (string.IsNullOrWhiteSpace(dlOwner))
                return string.Empty;

            return TrailingParenthesesPattern.Replace(dlOwner, string.Empty).Trim();
        }

        /// <summary>First word of each owner's display name: "AKASH GOWDA /EXT/..." → "AKASH".</summary>
        public static string GetOwnerFirstNames(string? dlOwner)
        {
            var names = GetOwnerDisplayName(dlOwner)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(n => n.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
                .Where(n => !string.IsNullOrWhiteSpace(n));

            return string.Join(", ", names);
        }

        /// <summary>
        /// Validates the address syntax and restricts it to the configured domain (or its sub-domains,
        /// e.g. ext.icicilombard.com) so a tampered request cannot redirect mail to an external address.
        /// </summary>
        private string? NormalizeAllowedEmail(string candidate)
        {
            try
            {
                if (candidate.Any(char.IsControl) || candidate.Length > 254)
                    return null;

                var address = new MailAddress(candidate.Trim());

                // Reject "Display Name <x@y>" forms – only a bare address is accepted.
                if (!string.Equals(address.Address, candidate.Trim(), StringComparison.OrdinalIgnoreCase))
                    return null;

                var host = address.Host.ToLowerInvariant();
                bool allowed = host == _emailDomain || host.EndsWith("." + _emailDomain, StringComparison.Ordinal);

                return allowed ? address.Address : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}
