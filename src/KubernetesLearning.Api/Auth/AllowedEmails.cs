namespace KubernetesLearning.Api.Auth;

public sealed class AllowedEmails
{
    private readonly HashSet<string> emails;

    public AllowedEmails(string? setting) =>
        emails = [.. (setting ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Normalize)];

    public bool IsEmpty => emails.Count == 0;

    public IReadOnlyList<string> Among(IEnumerable<string> candidates) =>
        [.. candidates.Select(Normalize).Where(emails.Contains).Distinct()];

    private static string Normalize(string email) => email.Trim().ToLowerInvariant();
}
