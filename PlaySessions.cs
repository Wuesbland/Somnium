using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace Somnium;

internal sealed class PlaySessions(Dispatcher dispatcher) : IDisposable
{
    private readonly Dictionary<Guid, Process> _active = [];
    public event Action? Exited;

    public bool IsRunning(Guid id) => _active.ContainsKey(id);

    public void Launch(GameEntry game)
    {
        if (IsRunning(game.Id))
            return;
        if (!File.Exists(game.Executable))
            throw new FileNotFoundException("找不到游戏启动文件，请在设置中更新路径。", game.Executable);

        var process = Process.Start(new ProcessStartInfo
        {
            FileName = game.Executable,
            WorkingDirectory = Path.GetDirectoryName(game.Executable)!,
            UseShellExecute = true
        }) ?? throw new InvalidOperationException("Windows 没有返回可跟踪的游戏进程。");
        Guid id = game.Id;
        _active.Add(id, process);
        process.Exited += (_, _) => dispatcher.InvokeAsync(() => EndSession(id, process));
        try
        {
            process.EnableRaisingEvents = true;
        }
        catch
        {
            _active.Remove(id);
            process.Dispose();
            throw;
        }
    }

    private void EndSession(Guid id, Process process)
    {
        if (!_active.TryGetValue(id, out Process? active) || active != process)
            return;
        _active.Remove(id);
        process.Dispose();
        Exited?.Invoke();
    }

    public void Dispose()
    {
        foreach (Process process in _active.Values)
            process.Dispose();
        _active.Clear();
    }
}
