using System.IO.Pipes;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;

namespace WindowsCleaner.Core.Ipc;

/// <summary>
/// Worker 侧的管道服务端。每个连接一个任务，一次一问一答，应答写完即断开。
/// PipeOptions.CurrentUserOnly：别的用户连不上（这是真正的隔离，HMAC 只是防篡改）。
/// </summary>
public sealed class PipeServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly byte[] _key;
    private readonly Func<PipeRequest, CancellationToken, Task<PipeResponse>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;

    public PipeServer(string pipeName, Func<PipeRequest, CancellationToken, Task<PipeResponse>> handler)
    {
        _pipeName = pipeName;
        _key = PipeFrame.DeriveKey(pipeName);
        _handler = handler;
    }

    public string PipeName => _pipeName;

    public void Start()
    {
        if (_acceptLoop is not null) return;
        _acceptLoop = Task.Run(AcceptLoopAsync);
        ActivityLog.Info("ipc", "Worker 管道已就绪：" + _pipeName);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(connected));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (_cts.IsCancellationRequested) break;
                ActivityLog.Warn("ipc", "接受连接失败：" + ex.Message);
                await Task.Delay(200).ConfigureAwait(false);
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream stream)
    {
        await using (stream.ConfigureAwait(false))
        {
            PipeResponse? response = null;
            string id = "";
            try
            {
                var payload = await PipeFrame.ReadAsync(stream, _key, _cts.Token).ConfigureAwait(false);
                if (payload is null) return;

                var text = System.Text.Encoding.UTF8.GetString(payload);
                var request = JsonUtil.TryDeserialize<PipeRequest>(text);
                if (request is null)
                {
                    response = PipeResponse.Fail("", "请求不是合法的 JSON 或字段缺失", "bad_request");
                }
                else
                {
                    id = request.Id;
                    response = await _handler(request, _cts.Token).ConfigureAwait(false);
                    response.Id = id;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                ActivityLog.Error("ipc", "处理请求异常：" + ex);
                response = PipeResponse.Fail(id, ex.Message, "worker_error");
            }

            if (response is null) return;
            try
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(JsonUtil.Serialize(response));
                await PipeFrame.WriteAsync(stream, bytes, _key, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ActivityLog.Warn("ipc", "写回应答失败：" + ex.Message);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _cts.Cancel();
            if (_acceptLoop is not null)
            {
                await Task.WhenAny(_acceptLoop, Task.Delay(1500)).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 退出路径不抛。
        }
        _cts.Dispose();
    }
}
