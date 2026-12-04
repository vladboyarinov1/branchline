namespace Branchline.Core;

public enum CommitDirection { Shared, Outgoing, Incoming }

public sealed partial class GitRepository
{
    public async Task<IReadOnlyDictionary<string, CommitDirection>> CommitDirectionsAsync(string head, string upstream, CancellationToken token = default)
    {
        if (!IsObjectHash(head) || !IsObjectHash(upstream)) throw new GitException("Invalid tracking revisions.");
        var result = await ReadAsync(["rev-list", "--left-right", "--max-count=10000", "--end-of-options", $"{head}...{upstream}", "--"], token);
        var directions = new Dictionary<string, CommitDirection>(StringComparer.Ordinal);
        foreach (var raw in result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length > 1 && line[0] is '<' or '>')
                directions[line[1..]] = line[0] == '<' ? CommitDirection.Outgoing : CommitDirection.Incoming;
        }
        return directions;
    }

    private static bool IsObjectHash(string hash) => hash.Length is 40 or 64 && hash.All(Uri.IsHexDigit);
}
