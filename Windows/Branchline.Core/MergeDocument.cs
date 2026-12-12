using System.Text;

namespace Branchline.Core;

public sealed class MergeDocument
{
    public sealed record Block(int Line, string Left, string Right)
    {
        public string? Result { get; set; }
    }

    private readonly List<string> context = [];
    public List<Block> Blocks { get; } = [];
    private static GitException Invalid() => new("Check the conflict markers in the file before staging.");

    public MergeDocument(string text)
    {
        int phase = 0, width = 0, number = 0, firstLine = 0;
        var common = new StringBuilder();
        var left = new StringBuilder();
        var right = new StringBuilder();
        for (int start = 0; start < text.Length;)
        {
            number++;
            int end = text.IndexOf('\n', start);
            var line = text.AsSpan(start, (end < 0 ? text.Length : end + 1) - start);
            start += line.Length;
            char sign = line[0];
            int count = 0;
            while (count < line.Length && line[count] == sign) count++;
            if (count >= 7 && "<|=>".Contains(sign) && (count == line.Length || char.IsWhiteSpace(line[count])) &&
                (sign != '=' || line[count..].Trim().IsEmpty))
            {
                if (phase == 0 && sign == '<')
                {
                    context.Add(common.ToString());
                    common.Clear();
                    firstLine = number;
                    width = count;
                    phase = 1;
                    continue;
                }
                if (phase != 0 && count == width)
                {
                    switch (phase, sign)
                    {
                        case (1, '|'): phase = 2; break;
                        case (1 or 2, '='): phase = 3; break;
                        case (3, '>'):
                            Blocks.Add(new(firstLine, left.ToString(), right.ToString()));
                            left.Clear(); right.Clear(); phase = 0; break;
                        default: throw Invalid();
                    }
                    continue;
                }
                if (sign == '>') throw Invalid();
            }
            if (phase == 0) common.Append(line);
            if (phase == 1) left.Append(line);
            if (phase == 3) right.Append(line);
        }
        if (phase != 0) throw Invalid();
        context.Add(common.ToString());
    }

    public string Merged()
    {
        var text = new StringBuilder(context[0]);
        for (int i = 0; i < Blocks.Count; i++)
        {
            var block = Blocks[i];
            var result = block.Result ?? throw Invalid();
            text.Append(result);
            if (result.Length > 0 && !result.EndsWith('\n') && (i + 1 < Blocks.Count || context[i+1].Length > 0))
                text.Append(block.Left.EndsWith("\r\n", StringComparison.Ordinal) || block.Right.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n");
            text.Append(context[i+1]);
        }
        return text.ToString();
    }
}

public sealed partial class GitRepository
{
    public async Task<string> ConflictStagesAsync(string path, CancellationToken token = default)
    {
        var stages = (await ReadAsync(["--literal-pathspecs", "ls-files", "-u", "-z", "--", path], token).ConfigureAwait(false)).Text;
        if (stages.Length == 0) throw new GitException("This conflict has already changed. Refresh the repository.");
        return stages;
    }
}
