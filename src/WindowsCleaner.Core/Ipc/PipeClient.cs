using System.IO.Pipes;
using System.Text;
using WindowsCleaner.Core.Json;

namespace WindowsCleaner.Core.Ipc;

/// <summary>
/// UI 侧的管道客户端。一次调用建一次连接（本机管道连接成本约 1 毫秒），
/// 好处是 Worker 重启后 UI 不需要重连逻辑，下一次调用自然就连上了。
/// </summary>
public static class PipeClient
{
    public static async Task<PipeResponse?> CallAsync(
        string pipeName,
        string method,
        object? payload = null,
        int timeoutMs = 120_000,
        CancellationToken ct = default)
    {
        var request = payload is null ? PipeRequest.Of(method) : PipeRequest.Of(method, payload);
        return await CallAsync(pipeName, request, timeoutMs, ct).ConfigureAwait(false);
    }

    public static async Task<PipeResponse?> CallAsync(string pipeName, PipeRequest request, int timeoutMs = 120_000, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await using var stream = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous,
                System.Security.Principal.TokenImpersonationLevel.Identification);

            await stream.ConnectAsync(3000, timeoutCts.Token).ConfigureAwait(false);

            var key = PipeFrame.DeriveKey(pipeName);
            var bytes = Encoding.UTF8.GetBytes(JsonUtil.Serialize(request));
            await PipeFrame.WriteAsync(stream, bytes, key, timeoutCts.Token).ConfigureAwait(false);

            var responseBytes = await PipeFrame.ReadAsync(stream, key, timeoutCts.Token).ConfigureAwait(false);
            if (responseBytes is null) return null;

            var response = JsonUtil.TryDeserialize<PipeResponse>(Encoding.UTF8.GetString(responseBytes));

            // 请求-响应必须对得上号：目前是「一连接一请求」，看着不会串；
            // 但将来任何复用连接/流水线的改动都会把 A 的应答交给 B（把 kill 的结果显示在 scan 上）。
            if (response is null || response.Id != request.Id)
                return PipeResponse.Fail(request.Id,
                    "应答与请求不匹配（请求 " + request.Id + "，应答 " + (response?.Id ?? "(空)") + "）",
                    "id_mismatch");

            return response;
        }
        catch (OperationCanceledException)
        {
            return PipeResponse.Fail(request.Id, "等 Worker 回应超时（" + timeoutMs + " 毫秒）", "timeout");
        }
        catch (IOException ex)
        {
            return PipeResponse.Fail(request.Id, "连不上 Worker：" + ex.Message, "worker_unreachable");
        }
        catch (UnauthorizedAccessException ex)
        {
            return PipeResponse.Fail(request.Id, "管道权限不足：" + ex.Message, "pipe_denied");
        }
        catch (InvalidDataException ex)
        {
            return PipeResponse.Fail(request.Id, "管道消息校验失败：" + ex.Message, "frame_invalid");
        }
    }

    /// <summary>Worker 是否在线（不做真正的工作，只连一下立刻断）。</summary>
    public static async Task<bool> IsAliveAsync(string pipeName, int timeoutMs = 600)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            await using var stream = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                System.Security.Principal.TokenImpersonationLevel.Identification);
            await stream.ConnectAsync(timeoutMs, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
