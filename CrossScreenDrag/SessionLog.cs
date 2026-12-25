using System.Text;
using System.Threading.Channels;

namespace CrossScreenDrag;

// 只在托盘模式使用。不让慢磁盘或写入错误阻塞拖动线程。
internal sealed class SessionLog : TextWriter
{
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Task _worker;
    public override Encoding Encoding => Encoding.UTF8;

    public SessionLog() => _worker = Task.Run(Drain);

    public override void WriteLine(string? value) => _lines.Writer.TryWrite($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {value}");

    private async Task Drain()
    {
        try
        {
            Directory.CreateDirectory(Preferences.Folder);
            string path = Path.Combine(Preferences.Folder, "session.log");
            while (await _lines.Reader.WaitToReadAsync())
            {
                if (File.Exists(path) && new FileInfo(path).Length >= 1024 * 1024) File.Move(path, path + ".old", true);
                using var stream = new StreamWriter(path, true, Encoding.UTF8) { AutoFlush = true };
                await foreach (string line in _lines.Reader.ReadAllAsync())
                {
                    await stream.WriteLineAsync(line);
                    if (stream.BaseStream.Position >= 1024 * 1024) break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 拖动功能不依赖日志目录 */ }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _lines.Writer.TryComplete()) _worker.Wait(500);
        base.Dispose(disposing);
    }
}
