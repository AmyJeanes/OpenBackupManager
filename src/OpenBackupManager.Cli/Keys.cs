using Spectre.Console;
using Spectre.Console.Rendering;

namespace OpenBackupManager.Cli;

// obm's console, seeing each key before Spectre's prompts do, because they can't go back, clear a line or start with
// an answer typed in themselves. Writing is the console's own, counted in rows, for what's been said to be taken back
internal sealed class Keys(IAnsiConsole console) : IAnsiConsole, IAnsiConsoleInput
{
    // Rows the cursor's moved down, and where it is in its row, with a full row waiting to wrap until the next
    // character, as a terminal does
    private int _column;

    public int Rows { get; private set; }

    private readonly Queue<ConsoleKeyInfo> _typed = new();

    // Characters in the line so far, for Ctrl+U to take back
    private int _line;

    // Whether they're shown as they're typed, which a secret in plain isn't
    private bool _echoed = true;

    // Esc throws GoingBackException, for a question that can go back
    public bool EscGoesBack { get; set; }

    // ← is taken as Esc, such as in a picker, whose own Esc goes back
    public bool LeftGoesBack { get; set; }

    public Profile Profile => console.Profile;

    public IAnsiConsoleCursor Cursor => console.Cursor;

    public IAnsiConsoleInput Input => this;

    public IExclusivityMode ExclusivityMode => console.ExclusivityMode;

    public RenderPipeline Pipeline => console.Pipeline;

    // Before each question, with what's typed in for them, if anything
    public void Start(string? typed = null, bool echoed = true)
    {
        _typed.Clear();
        _line = 0;
        _echoed = echoed;
        foreach (var character in typed ?? "")
        {
            _typed.Enqueue(new ConsoleKeyInfo(character, default, shift: false, alt: false, control: false));
        }
    }

    public void Clear(bool home) => console.Clear(home);

    public void Write(IRenderable renderable)
    {
        Count(renderable);
        console.Write(renderable);
    }

    // Back to the start of the row it was at, clearing everything after it. Only for rows that were all written here,
    // and not past a picker, which moves the cursor itself
    public void EraseTo(int rows)
    {
        console.Write(new ControlCode((Rows > rows ? $"\u001b[{Rows - rows}A" : "") + "\r\u001b[J"));
        Rows = rows;
        _column = 0;
    }

    private void Count(IRenderable renderable)
    {
        var width = console.Profile.Width;
        foreach (var segment in renderable.Render(RenderOptions.Create(console, console.Profile.Capabilities), width))
        {
            if (segment.IsControlCode)
            {
                continue;
            }

            if (segment.IsLineBreak)
            {
                Rows++;
                _column = 0;
                continue;
            }

            foreach (var character in segment.Text)
            {
                switch (character)
                {
                    case '\n':
                        Rows++;
                        _column = 0;
                        break;
                    case '\r':
                        _column = 0;
                        break;
                    case '\b':
                        _column = Math.Max(0, _column - 1);
                        break;
                    default:
                        if (_column == width)
                        {
                            Rows++;
                            _column = 0;
                        }

                        _column++;
                        break;
                }
            }
        }
    }

    public void WriteAnsi(Action<AnsiWriter> action) => console.WriteAnsi(action);

    public bool IsKeyAvailable() => _typed.Count > 0 || console.Input.IsKeyAvailable();

    public ConsoleKeyInfo? ReadKey(bool intercept) => Seen(_typed.Count > 0 ? _typed.Dequeue() : console.Input.ReadKey(intercept));

    public async Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) =>
        Seen(_typed.Count > 0 ? _typed.Dequeue() : await console.Input.ReadKeyAsync(intercept, cancellationToken));

    // Ctrl+U as a Backspace for each character, as a terminal's own line editing does. By its character too, because
    // Spectre's TestConsole gives capitals Control
    private ConsoleKeyInfo? Seen(ConsoleKeyInfo? read)
    {
        if (read is not { } key)
        {
            return null;
        }

        if (key.Key == ConsoleKey.LeftArrow && LeftGoesBack)
        {
            key = new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, shift: false, alt: false, control: false);
        }

        // Said in place of what was typed, so the line ends rather than running into the question before
        if (key.Key == ConsoleKey.Escape && EscGoesBack)
        {
            if (_echoed)
            {
                this.Write(string.Concat(Enumerable.Repeat("\b \b", _line)));
            }

            this.MarkupLine("[grey]Back[/]");
            throw new GoingBackException();
        }

        if (key is { Key: ConsoleKey.U, Modifiers: ConsoleModifiers.Control, KeyChar: '\u0015' })
        {
            for (var i = 0; i < _line; i++)
            {
                _typed.Enqueue(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, shift: false, alt: false, control: false));
            }

            return _typed.Count > 0 ? Seen(_typed.Dequeue()) : null;
        }

        _line = key.Key switch
        {
            ConsoleKey.Enter => 0,
            ConsoleKey.Backspace => Math.Max(0, _line - 1),
            _ when !char.IsControl(key.KeyChar) => _line + 1,
            _ => _line,
        };
        return key;
    }
}

// Esc, at a question that can go back
internal sealed class GoingBackException : Exception;
