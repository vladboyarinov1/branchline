using System.Text;

namespace Branchline.Windows;

public sealed class TerminalTranscript
{
    private readonly List<StringBuilder> lines = [new()];
    private readonly StringBuilder parameters = new(32);
    private readonly int maxLines;
    private readonly int maxColumns;
    private EscapeState state;
    private int row;
    private int column;
    private int savedRow;
    private int savedColumn;
    private int viewportRows = 24;

    public TerminalTranscript(int maxLines = 300, int maxColumns = 512)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLines, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxColumns, 2);
        this.maxLines = maxLines;
        this.maxColumns = maxColumns;
    }

    public void Append(string text)
    {
        foreach (var character in text)
        {
            switch (state)
            {
                case EscapeState.Text:
                    AppendCharacter(character);
                    break;
                case EscapeState.Escape:
                    StartEscape(character);
                    break;
                case EscapeState.Sequence:
                    ReadSequence(character);
                    break;
                case EscapeState.ControlString:
                    if (character == '\a') state = EscapeState.Text;
                    if (character == '\u001b') state = EscapeState.ControlStringEnd;
                    break;
                case EscapeState.ControlStringEnd:
                    state = character == '\\' ? EscapeState.Text : EscapeState.ControlString;
                    break;
                case EscapeState.Charset:
                    state = EscapeState.Text;
                    break;
            }
        }
    }

    public int ViewportRows
    {
        get => viewportRows;
        set => viewportRows = Math.Clamp(value, 1, maxLines);
    }

    public void Clear()
    {
        lines.Clear();
        lines.Add(new StringBuilder());
        row = column = savedRow = savedColumn = 0;
        state = EscapeState.Text;
        parameters.Clear();
    }

    public override string ToString()
    {
        var result = new StringBuilder();
        for (var index = 0; index < lines.Count; index++)
        {
            if (index > 0) result.Append('\n');
            result.Append(lines[index]);
        }
        return result.ToString();
    }

    private void AppendCharacter(char character)
    {
        switch (character)
        {
            case '\u001b': state = EscapeState.Escape; return;
            case '\r': column = 0; return;
            case '\n': MoveTo(row + 1, 0); return;
            case '\b': column = Math.Max(0, column - 1); return;
            case '\t': column = Math.Min(maxColumns, (column / 8 + 1) * 8); return;
        }

        if (char.IsControl(character) || column >= maxColumns) return;
        var line = lines[row];
        if (line.Length < column) line.Append(' ', column - line.Length);
        if (line.Length == column)
            line.Append(character);
        else
            line[column] = character;
        column++;
    }

    private void StartEscape(char character)
    {
        parameters.Clear();
        state = character switch
        {
            '[' => EscapeState.Sequence,
            ']' or 'P' or 'X' or '^' or '_' => EscapeState.ControlString,
            '(' or ')' or '*' or '+' => EscapeState.Charset,
            _ => EscapeState.Text
        };
        switch (character)
        {
            case '7': SaveCursor(); break;
            case '8': MoveTo(savedRow, savedColumn); break;
            case 'D': MoveTo(row + 1, column); break;
            case 'E': MoveTo(row + 1, 0); break;
            case 'M': MoveTo(row - 1, column); break;
            case 'c': Clear(); break;
        }
    }

    private void ReadSequence(char character)
    {
        if (character == '\u001b')
        {
            state = EscapeState.Escape;
            return;
        }
        if (character < '@' || character > '~')
        {
            if (parameters.Length < 64) parameters.Append(character);
            return;
        }

        state = EscapeState.Text;
        if (parameters.Length > 0 && parameters[0] is '?' or '>' or '<' or '=') return;
        var first = Parameter(0);
        var count = Math.Clamp(first, 1, Math.Max(maxColumns, maxLines));
        switch (character)
        {
            case 'A': MoveTo(row - count, column); break;
            case 'B': case 'e': MoveTo(row + count, column); break;
            case 'C': case 'a': MoveTo(row, column + count); break;
            case 'D': MoveTo(row, column - count); break;
            case 'E': MoveTo(row + count, 0); break;
            case 'F': MoveTo(row - count, 0); break;
            case 'G': case '\x60': MoveTo(row, count - 1); break;
            case 'd': MoveTo(Math.Max(0, lines.Count - viewportRows) + count - 1, column); break;
            case 'H': case 'f':
                MoveTo(Math.Max(0, lines.Count - viewportRows) + count - 1,
                    Math.Clamp(Parameter(1), 1, maxColumns) - 1);
                break;
            case 'J': EraseDisplay(first); break;
            case 'K': EraseLine(first); break;
            case 'X':
                var line = lines[row];
                for (var index = column; index < Math.Min(column + count, line.Length); index++)
                    line[index] = ' ';
                break;
            case 's': SaveCursor(); break;
            case 'u': MoveTo(savedRow, savedColumn); break;
        }
    }

    private int Parameter(int index)
    {
        var field = 0;
        var value = 0;
        for (var position = 0; position < parameters.Length; position++)
        {
            var character = parameters[position];
            if (character == ';')
            {
                if (field == index) return value;
                field++;
                continue;
            }
            if (field == index && character is >= '0' and <= '9')
                value = Math.Min(32767, value * 10 + character - '0');
        }
        return field == index ? value : 0;
    }

    private void SaveCursor()
    {
        savedRow = row;
        savedColumn = column;
    }

    private void MoveTo(int nextRow, int nextColumn)
    {
        row = Math.Clamp(nextRow, 0, lines.Count - 1 + maxLines);
        column = Math.Clamp(nextColumn, 0, maxColumns);
        if (row >= maxLines)
        {
            var excess = row - maxLines + 1;
            var remove = Math.Min(lines.Count, Math.Max(excess, Math.Min(32, maxLines / 4)));
            lines.RemoveRange(0, remove);
            row = Math.Min(row - remove, maxLines - 1);
            savedRow = Math.Max(0, savedRow - remove);
        }
        while (lines.Count <= row) lines.Add(new StringBuilder());
    }

    private void EraseLine(int mode)
    {
        var line = lines[row];
        switch (mode)
        {
            case 0:
                line.Length = Math.Min(line.Length, column);
                break;
            case 1:
                for (var index = 0; index < Math.Min(line.Length, column + 1); index++)
                    line[index] = ' ';
                break;
            case 2:
                line.Clear();
                break;
        }
    }

    private void EraseDisplay(int mode)
    {
        switch (mode)
        {
            case 0:
                EraseLine(0);
                lines.RemoveRange(row + 1, lines.Count - row - 1);
                break;
            case 1:
                EraseLine(1);
                for (var index = 0; index < row; index++) lines[index].Clear();
                break;
            case 2:
            case 3:
                Clear();
                break;
        }
    }

    private enum EscapeState { Text, Escape, Sequence, ControlString, ControlStringEnd, Charset }
}
