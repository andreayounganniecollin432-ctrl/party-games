using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;

namespace NameplateSync.Rendering;

/// <summary>
/// 渲染通道注册与调度器。
/// 按 Order 从小到大执行已启用的通道；单个通道 Initialize 失败或 Render 抛异常会被隔离并记录日志，不影响其他通道。
/// </summary>
public sealed class RenderPassRegistry : IDisposable
{
    private sealed class PassEntry
    {
        public PassEntry(IRenderPass pass, long sequence)
        {
            Pass = pass;
            Sequence = sequence;
        }

        public IRenderPass Pass { get; }
        public long Sequence { get; }
        public bool Initialized { get; set; }
        public bool InitializeFailed { get; set; }
        public long LastRenderErrorTicks { get; set; }
    }

    private static readonly long RenderErrorLogIntervalTicks = TimeSpan.FromSeconds(5).Ticks;

    private readonly IPluginLog log;
    private readonly object syncLock = new();
    private readonly List<PassEntry> entries = new();

    private PassEntry[] snapshot = Array.Empty<PassEntry>();
    private bool dirty;
    private bool disposed;
    private long nextSequence;

    public RenderPassRegistry(IPluginLog log)
    {
        this.log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>当前已注册且启用的通道中，是否全部都在 Initialize 阶段失败。</summary>
    public bool AllEnabledPassesFailedInitialization
    {
        get
        {
            lock (syncLock)
            {
                var enabledCount = 0;
                var failedCount = 0;
                foreach (var entry in entries)
                {
                    if (!entry.Pass.Enabled)
                        continue;

                    enabledCount++;
                    if (entry.InitializeFailed)
                        failedCount++;
                }

                return enabledCount > 0 && failedCount == enabledCount;
            }
        }
    }

    /// <summary>注册渲染通道；同名通道不会重复注册。</summary>
    public bool Register(IRenderPass pass)
    {
        ArgumentNullException.ThrowIfNull(pass);

        lock (syncLock)
        {
            if (disposed)
                return false;

            foreach (var existing in entries)
            {
                if (ReferenceEquals(existing.Pass, pass) ||
                    string.Equals(existing.Pass.Name, pass.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            entries.Add(new PassEntry(pass, nextSequence++));
            dirty = true;
            return true;
        }
    }

    /// <summary>按名称移除通道并可选释放其资源。</summary>
    public bool Unregister(string name, bool disposePass = true)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        PassEntry? removed = null;
        lock (syncLock)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (string.Equals(entries[i].Pass.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    removed = entries[i];
                    entries.RemoveAt(i);
                    dirty = true;
                    break;
                }
            }
        }

        if (removed == null)
            return false;

        if (disposePass)
            SafeDisposePass(removed.Pass);

        return true;
    }

    /// <summary>按名称启用或禁用通道。</summary>
    public bool SetEnabled(string name, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        lock (syncLock)
        {
            foreach (var entry in entries)
            {
                if (string.Equals(entry.Pass.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    entry.Pass.Enabled = enabled;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>获取当前按 Order 排序后的通道只读快照。</summary>
    public IReadOnlyList<IRenderPass> GetOrderedPasses()
    {
        var current = GetSortedSnapshot();
        var list = new IRenderPass[current.Length];
        for (var i = 0; i < current.Length; i++)
        {
            list[i] = current[i].Pass;
        }
        return list;
    }

    /// <summary>允许之前 Initialize 失败的通道在下次渲染时重试初始化（用于用户重新开启开关时）。</summary>
    internal void ResetFailedInitializations()
    {
        lock (syncLock)
        {
            foreach (var entry in entries)
            {
                entry.InitializeFailed = false;
                entry.LastRenderErrorTicks = 0;
            }
        }
    }

    /// <summary>当设备更换时释放所有旧通道实例并重置状态。</summary>
    internal void DisposeAllPasses()
    {
        PassEntry[] toDispose;
        lock (syncLock)
        {
            toDispose = entries.ToArray();
            entries.Clear();
            snapshot = Array.Empty<PassEntry>();
            dirty = false;
        }

        foreach (var entry in toDispose)
        {
            SafeDisposePass(entry.Pass);
        }
    }

    /// <summary>
    /// 按 Order 从小到大执行所有已启用通道。
    /// 单个通道初始化失败或渲染抛异常都会被隔离处理，不会波及其他通道。
    /// </summary>
    public void RenderAll(D3DContext ctx, float deltaSeconds)
    {
        if (ctx == null || !ctx.IsReady || !ctx.IsDeviceHealthy || !ctx.HasValidSize)
            return;

        var ordered = GetSortedSnapshot();
        for (var i = 0; i < ordered.Length; i++)
        {
            var entry = ordered[i];
            var pass = entry.Pass;
            if (!pass.Enabled || entry.InitializeFailed)
                continue;

            if (!entry.Initialized)
            {
                bool ok;
                try
                {
                    ok = pass.Initialize(ctx);
                }
                catch (Exception ex)
                {
                    log.Error(ex, $"[D3DRenderLayer] 通道 {pass.Name} Initialize 抛出异常，已隔离禁用该通道。");
                    entry.InitializeFailed = true;
                    continue;
                }

                if (!ok)
                {
                    log.Error($"[D3DRenderLayer] 通道 {pass.Name} Initialize 返回 false，已隔离禁用该通道。");
                    entry.InitializeFailed = true;
                    continue;
                }

                entry.Initialized = true;
            }

            try
            {
                pass.Render(ctx, deltaSeconds);
            }
            catch (Exception ex)
            {
                var nowTicks = DateTime.UtcNow.Ticks;
                if (nowTicks - entry.LastRenderErrorTicks >= RenderErrorLogIntervalTicks)
                {
                    entry.LastRenderErrorTicks = nowTicks;
                    log.Error(ex, $"[D3DRenderLayer] 通道 {pass.Name} Render 抛出异常（已跳过本帧并继续执行其他通道）。");
                }
            }
        }
    }

    private PassEntry[] GetSortedSnapshot()
    {
        lock (syncLock)
        {
            if (disposed)
                return Array.Empty<PassEntry>();

            if (!dirty)
                return snapshot;

            entries.Sort(static (a, b) =>
            {
                var orderCmp = a.Pass.Order.CompareTo(b.Pass.Order);
                return orderCmp != 0 ? orderCmp : a.Sequence.CompareTo(b.Sequence);
            });

            snapshot = entries.ToArray();
            dirty = false;
            return snapshot;
        }
    }

    private void SafeDisposePass(IRenderPass pass)
    {
        try
        {
            pass.Dispose();
        }
        catch (Exception ex)
        {
            log.Warning(ex, $"[D3DRenderLayer] 释放通道 {pass.Name} 时发生异常（已忽略）。");
        }
    }

    public void Dispose()
    {
        lock (syncLock)
        {
            if (disposed)
                return;

            disposed = true;
        }

        DisposeAllPasses();
    }
}
