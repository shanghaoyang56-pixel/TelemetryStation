using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Infrastructure.Services;

/// <summary>待升级的固件。CRC-32 在加载时算好。</summary>
public sealed record FirmwareImage(string Version, byte[] Data)
{
    public uint Crc32 { get; } = Protocol.Crc32.Compute(Data);
}

/// <param name="Sent">下位机已确认收到的字节数。</param>
/// <param name="Total">总字节数。</param>
/// <param name="ResumedFrom">本次从哪个位置开始传，大于 0 表示续传。</param>
/// <param name="Recoveries">传输中断后恢复的次数。</param>
public sealed record FirmwareProgress(int Sent, int Total, int ResumedFrom, int Recoveries);

public sealed class FirmwareUpdateException(string message) : Exception(message);

/// <summary>支持固件升级的数据源（自定义协议）。</summary>
public interface IFirmwareTarget
{
    /// <summary>读取下位机当前运行的固件版本，无应答返回 null。</summary>
    Task<string?> QueryFirmwareVersionAsync(CancellationToken cancellationToken = default);

    /// <summary>执行升级，成功返回新版本号，失败抛 FirmwareUpdateException。</summary>
    Task<string> UpdateFirmwareAsync(FirmwareImage image, IProgress<FirmwareProgress>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// 固件升级：开始 → 逐块发送（每块等应答再发下一块）→ 整包 CRC-32 校验。
/// 进度以下位机应答的 NextOffset 为准，所以丢应答、重复块、断线重连、下位机重启都会自动对齐到正确位置。
/// </summary>
public sealed class FirmwareUpdateService(CommandService commands, Func<ConnectionState> linkState, ILogger logger) : IFirmwareTarget
{
    private readonly SemaphoreSlim _running = new(1, 1);

    /// <summary>连续这么多次恢复都没有新进展就放弃。</summary>
    public int MaxStalledRecoveries { get; init; } = 5;

    /// <summary>断线后等待重连的最长时间。</summary>
    public TimeSpan ReconnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public async Task<string?> QueryFirmwareVersionAsync(CancellationToken cancellationToken = default) =>
        (await commands.SendFirmwareAsync(CommandCode.FirmwareQuery, [], cancellationToken))?.Version;

    public async Task<string> UpdateFirmwareAsync(FirmwareImage image, IProgress<FirmwareProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!await _running.WaitAsync(0, cancellationToken))
        {
            throw new FirmwareUpdateException("已有升级正在进行");
        }

        try
        {
            return await RunAsync(image, progress, cancellationToken);
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task<string> RunAsync(FirmwareImage image, IProgress<FirmwareProgress>? progress, CancellationToken ct)
    {
        var state = new TransferState();
        var checksumFailures = 0;
        while (true)
        {
            try
            {
                await WaitForLinkAsync(ct);
                var reply = await RequestAsync(CommandCode.FirmwareBegin,
                    new FirmwareBeginPayload((uint)image.Data.Length, image.Crc32, image.Version).Encode(), ct);
                if (reply.Result != FirmwareResult.Ok)
                {
                    throw new FirmwareUpdateException($"下位机拒绝升级：{Describe(reply.Result)}");
                }

                state.ResumedFrom = (int)reply.NextOffset;
                reply = await SendBlocksAsync(image, reply.NextOffset, state, progress, ct);
                switch (reply.Result)
                {
                    case FirmwareResult.Ok:
                        logger.LogInformation("固件升级完成，版本 {Version}，恢复 {Count} 次", reply.Version, state.Recoveries);
                        return reply.Version;

                    case FirmwareResult.ChecksumError when ++checksumFailures < 2:
                        logger.LogWarning("固件整包校验失败，重新传输一次");
                        state.Confirmed = 0;
                        break;

                    case FirmwareResult.ChecksumError:
                        throw new FirmwareUpdateException("整包校验连续失败，请检查固件文件和存储器");

                    default:
                        state.OnStalled(MaxStalledRecoveries, Describe(reply.Result));
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("固件传输中断：{Message}，已确认 {Sent} 字节，准备续传", ex.Message, state.Confirmed);
                state.OnStalled(MaxStalledRecoveries, ex.Message);
                await Task.Delay(100, ct);
            }
        }
    }

    /// <summary>从 offset 开始发完剩余数据并请求校验；中途需要重新开始时返回对应的应答。</summary>
    private async Task<FirmwareReplyPayload> SendBlocksAsync(FirmwareImage image, uint offset, TransferState state,
        IProgress<FirmwareProgress>? progress, CancellationToken ct)
    {
        while (offset < image.Data.Length)
        {
            Report(offset);
            var length = Math.Min(FirmwareDataPayload.MaxBlockSize, image.Data.Length - (int)offset);
            var block = image.Data.AsSpan((int)offset, length).ToArray();
            var reply = await RequestAsync(CommandCode.FirmwareData, new FirmwareDataPayload(offset, block).Encode(), ct);
            if (reply.Result != FirmwareResult.Ok)
            {
                return reply; // 回到外层重新 Begin，由下位机给出正确的偏移
            }

            offset = reply.NextOffset;
        }

        Report(offset);
        return await RequestAsync(CommandCode.FirmwareEnd, [], ct);

        void Report(uint confirmed)
        {
            state.OnProgress((int)confirmed);
            progress?.Report(new FirmwareProgress((int)confirmed, image.Data.Length, state.ResumedFrom, state.Recoveries));
        }
    }

    private async Task<FirmwareReplyPayload> RequestAsync(CommandCode command, byte[] payload, CancellationToken ct) =>
        await commands.SendFirmwareAsync(command, payload, ct) ?? throw new TimeoutException("下位机没有应答");

    private async Task WaitForLinkAsync(CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)ReconnectTimeout.TotalMilliseconds;
        while (linkState() != ConnectionState.Connected)
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new FirmwareUpdateException("等待重连超时，升级中止；重新连接后再次升级会从断点继续");
            }

            await Task.Delay(50, ct);
        }
    }

    private static string Describe(FirmwareResult result) => result switch
    {
        FirmwareResult.OffsetMismatch => "数据偏移不一致",
        FirmwareResult.ChecksumError => "整包校验失败",
        FirmwareResult.InvalidArgument => "固件大小不合法",
        FirmwareResult.NotStarted => "升级状态已丢失",
        _ => result.ToString(),
    };

    private sealed class TransferState
    {
        private int _stalled;

        public int Confirmed { get; set; }
        public int ResumedFrom { get; set; }
        public int Recoveries { get; private set; }

        public void OnProgress(int confirmed)
        {
            if (confirmed > Confirmed)
            {
                Confirmed = confirmed;
                _stalled = 0;
            }
        }

        public void OnStalled(int limit, string reason)
        {
            Recoveries++;
            if (++_stalled > limit)
            {
                throw new FirmwareUpdateException($"多次重试没有进展，升级中止：{reason}");
            }
        }
    }
}
