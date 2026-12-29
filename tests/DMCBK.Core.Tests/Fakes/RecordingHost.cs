using System.Collections.Concurrent;
using DMCBK.Core.Commands;

namespace DMCBK.Core.Tests.Fakes;

/// <summary>A host that keeps every line background work writes, so a test can wait for one.</summary>
internal sealed class RecordingHost : IHostInterface, ICommandOutput
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IUserPrompt? Prompt => null;

    public Umpk.Auth.IAuthInteraction? AuthInteraction => null;

    public ICommandOutput? CommandOutput => this;

    public IHostUi? Ui => null;

    public void WriteLine(string text) => _lines.Enqueue(text);

    public async Task WaitForAsync(string line, CancellationToken ct)
    {
        while (!_lines.Contains(line))
            await Task.Delay(10, ct);
    }
}
