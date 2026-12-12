using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Dalamud.Hooking;
using Dalamud.Interface;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using TerraFXWindows = TerraFX.Interop.Windows.Windows;

namespace NameplateSync.Rendering;

/// <summary>
/// FFXIV D3D11 额外渲染层基础设施。
/// 通过 FFXIVClientStructs 获取主 SwapChain 并在校验与 UiBuilder.DeviceHandle 一致后，
/// Hook IDXGISwapChain::Present（vtable[8]），在调用 Original 之前执行已注册的 RenderPass。
/// 任何关键步骤失败（取不到 SwapChain、Hook 失败、着色器编译失败、设备丢失）均自动熔断禁用并写日志，绝不抛异常。
/// </summary>
public sealed unsafe class D3DRenderLayer : IDisposable
{
    private const int PresentVTableIndex = 8;
    private const uint DxgiPresentTestFlag = 0x00000001u;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PresentDelegate(IDXGISwapChain* swapChain, uint syncInterval, uint flags);

    private readonly IUiBuilder uiBuilder;
    private readonly IGameInteropProvider interopProvider;
    private readonly IPluginLog log;
    private readonly D3DContext context;
    private readonly PresentDelegate presentDetourDelegate;
    private readonly object lifecycleLock = new();

    private Hook<PresentDelegate>? presentHook;
    private PresentDelegate? originalPresent;
    private IDXGISwapChain* targetSwapChain;
    private nint boundDeviceIdentity;
    private bool resizeSubscribed;

    private int activeFlag;
    private int faultedFlag;
    private int disposedFlag;
    private int resizeFlag;
    private int inFlightRenderCount;
    private long lastFrameTimestamp;

    public D3DRenderLayer(
        IUiBuilder uiBuilder,
        IGameInteropProvider interopProvider,
        IPluginLog log)
    {
        this.uiBuilder = uiBuilder ?? throw new ArgumentNullException(nameof(uiBuilder));
        this.interopProvider = interopProvider ?? throw new ArgumentNullException(nameof(interopProvider));
        this.log = log ?? throw new ArgumentNullException(nameof(log));

        context = new D3DContext(log);
        Registry = new RenderPassRegistry(log);
        presentDetourDelegate = PresentDetour;
    }

    /// <summary>渲染通道注册器。</summary>
    public RenderPassRegistry Registry { get; }

    /// <summary>渲染层当前是否处于激活Hook并渲染状态。</summary>
    public bool IsActive => Volatile.Read(ref activeFlag) != 0 && Volatile.Read(ref faultedFlag) == 0 && Volatile.Read(ref disposedFlag) == 0;

    /// <summary>是否已因异常或设备丢失触发自动熔断。</summary>
    public bool IsFaulted => Volatile.Read(ref faultedFlag) != 0;

    /// <summary>最近一次触发熔断的原因说明。</summary>
    public string? LastFaultReason { get; private set; }

    /// <summary>
    /// 重置熔断标志（例如用户在 UI 中关闭开关后再重新开启时调用）。
    /// </summary>
    public void ResetFault()
    {
        lock (lifecycleLock)
        {
            if (Volatile.Read(ref disposedFlag) != 0)
                return;

            Volatile.Write(ref faultedFlag, 0);
            LastFaultReason = null;
            context.Shaders.ResetFailureState();
            Registry.ResetFailedInitializations();
        }
    }

    /// <summary>
    /// 启动渲染层：校验主 SwapChain、连接 D3D11 设备、Hook Present 并订阅 ResizeBuffers。
    /// 当配置关闭时请勿调用此方法，以保证零侵入与零开销。
    /// </summary>
    public bool Start()
    {
        lock (lifecycleLock)
        {
            if (Volatile.Read(ref disposedFlag) != 0)
                return false;

            if (Volatile.Read(ref activeFlag) != 0 && presentHook != null)
                return true;

            if (Volatile.Read(ref faultedFlag) != 0)
                return false;

            try
            {
                if (!TryResolveMainSwapChainAndDevice(out var swapChain, out var scDevice, out var presentAddress))
                {
                    return false;
                }

                using var deviceGuard = new ComPtr<ID3D11Device>();
                deviceGuard.Attach(scDevice);

                if (boundDeviceIdentity != nint.Zero && boundDeviceIdentity != (nint)deviceGuard.Get())
                {
                    TripFaultLocked("检测到 D3D11 设备实例发生变更，无法安全复用渲染层，已自动禁用。", null);
                    return false;
                }

                if (!context.AttachDevice(deviceGuard.Get()))
                {
                    TripFaultLocked($"绑定 D3D11 设备失败或设备已丢失 (HRESULT=0x{context.LastDeviceRemovedReason:X8})。", null);
                    return false;
                }

                boundDeviceIdentity = (nint)deviceGuard.Get();
                targetSwapChain = swapChain;

                var hook = interopProvider.HookFromAddress(presentAddress, presentDetourDelegate);
                originalPresent = hook.OriginalDisposeSafe ?? hook.Original;
                hook.Enable();
                presentHook = hook;

                if (!resizeSubscribed)
                {
                    uiBuilder.ResizeBuffers += OnResizeBuffers;
                    resizeSubscribed = true;
                }

                lastFrameTimestamp = 0;
                Volatile.Write(ref activeFlag, 1);

                log.Information(
                    $"[D3DRenderLayer] 已启动: SwapChain=0x{(nint)swapChain:X}, Present=0x{presentAddress:X}, Backend={hook.BackendName}");
                return true;
            }
            catch (Exception ex)
            {
                TripFaultLocked("启动 D3DRenderLayer 失败", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// 安全停止渲染层：取消 Present Hook 与 ResizeBuffers 订阅，并等待帧内渲染退出。
    /// </summary>
    public void Stop()
    {
        lock (lifecycleLock)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        Volatile.Write(ref activeFlag, 0);

        if (resizeSubscribed)
        {
            try
            {
                uiBuilder.ResizeBuffers -= OnResizeBuffers;
            }
            catch (Exception ex)
            {
                log.Warning(ex, "[D3DRenderLayer] 取消订阅 UiBuilder.ResizeBuffers 时发生异常。");
            }
            resizeSubscribed = false;
        }

        var hook = presentHook;
        presentHook = null;

        if (hook != null)
        {
            try
            {
                if (hook.IsEnabled)
                    hook.Disable();
            }
            catch (Exception ex)
            {
                log.Warning(ex, "[D3DRenderLayer] 禁用 Present Hook 时发生异常。");
            }

            WaitForInFlightRenders(500);

            try
            {
                hook.Dispose();
            }
            catch (Exception ex)
            {
                log.Warning(ex, "[D3DRenderLayer] 释放 Present Hook 时发生异常。");
            }
        }
        else
        {
            WaitForInFlightRenders(500);
        }

        targetSwapChain = null;
        lastFrameTimestamp = 0;
    }

    private bool TryResolveMainSwapChainAndDevice(
        out IDXGISwapChain* mainSwapChain,
        out ID3D11Device* d3dDevice,
        out nint presentAddress)
    {
        mainSwapChain = null;
        d3dDevice = null;
        presentAddress = nint.Zero;

        var kernelDevice = Device.Instance();
        if (kernelDevice == null || kernelDevice->SwapChain == null || kernelDevice->SwapChain->DXGISwapChain == null)
        {
            TripFaultLocked("无法从 FFXIVClientStructs Device.Instance()->SwapChain->DXGISwapChain 获取主 SwapChain。", null);
            return false;
        }

        var swapChain = (IDXGISwapChain*)kernelDevice->SwapChain->DXGISwapChain;
        if (swapChain->lpVtbl == null || swapChain->lpVtbl[PresentVTableIndex] == null)
        {
            TripFaultLocked("主 SwapChain vtable 或 vtable[8] (Present) 指针为空，可能处于异常 Hook 状态。", null);
            return false;
        }

        var uiDevicePtr = uiBuilder.DeviceHandle;
        if (uiDevicePtr == nint.Zero)
        {
            TripFaultLocked("UiBuilder.DeviceHandle 为空，D3D11 设备尚未就绪。", null);
            return false;
        }

        using ComPtr<ID3D11Device> scDevice = default;
        var hr = swapChain->GetDevice(TerraFXWindows.__uuidof<ID3D11Device>(), (void**)scDevice.GetAddressOf());
        if (hr.FAILED || scDevice.Get() == null)
        {
            TripFaultLocked($"SwapChain->GetDevice 失败 (HRESULT=0x{hr.Value:X8})。", null);
            return false;
        }

        // 按 COM 标识规则将两侧均 QueryInterface 为 IUnknown 后再比对指针，确认是同一个主 D3D11 设备
        using ComPtr<IUnknown> scUnknown = default;
        using ComPtr<IUnknown> uiUnknown = default;
        var hrSc = scDevice.Get()->QueryInterface(TerraFXWindows.__uuidof<IUnknown>(), (void**)scUnknown.GetAddressOf());
        var hrUi = ((IUnknown*)uiDevicePtr)->QueryInterface(TerraFXWindows.__uuidof<IUnknown>(), (void**)uiUnknown.GetAddressOf());
        if (hrSc.FAILED || hrUi.FAILED || scUnknown.Get() == null || scUnknown.Get() != uiUnknown.Get())
        {
            TripFaultLocked("SwapChain 所属设备与 UiBuilder.DeviceHandle 不一致，跳过挂接以防多设备冲突。", null);
            return false;
        }

        DXGI_SWAP_CHAIN_DESC scDesc;
        hr = swapChain->GetDesc(&scDesc);
        if (hr.FAILED)
        {
            TripFaultLocked($"SwapChain->GetDesc 失败 (HRESULT=0x{hr.Value:X8})。", null);
            return false;
        }

        mainSwapChain = swapChain;
        d3dDevice = scDevice.Detach();
        presentAddress = (nint)swapChain->lpVtbl[PresentVTableIndex];
        return true;
    }

    private int PresentDetour(IDXGISwapChain* swapChain, uint syncInterval, uint flags)
    {
        var orig = originalPresent ?? presentHook?.OriginalDisposeSafe ?? presentHook?.Original;

        // 严格只在激活、非熔断、非缩放、主 SwapChain 且非 DXGI_PRESENT_TEST 时执行绘制；
        // 绘制必须在调用 orig（Dalamud Present + 真正 DXGI Present）之前完成。
        if (Volatile.Read(ref activeFlag) != 0 &&
            Volatile.Read(ref faultedFlag) == 0 &&
            Volatile.Read(ref disposedFlag) == 0 &&
            Volatile.Read(ref resizeFlag) == 0 &&
            swapChain != null &&
            swapChain == targetSwapChain &&
            (flags & DxgiPresentTestFlag) == 0)
        {
            Interlocked.Increment(ref inFlightRenderCount);
            try
            {
                if (Volatile.Read(ref activeFlag) != 0 &&
                    Volatile.Read(ref faultedFlag) == 0 &&
                    Volatile.Read(ref disposedFlag) == 0 &&
                    Volatile.Read(ref resizeFlag) == 0)
                {
                    RenderFrameBeforePresent(swapChain);
                }
            }
            catch (Exception ex)
            {
                TripFaultFromRenderThread("PresentDetour 执行渲染帧时发生异常", ex);
            }
            finally
            {
                Interlocked.Decrement(ref inFlightRenderCount);
            }
        }

        return orig != null ? orig(swapChain, syncInterval, flags) : 0;
    }

    private void RenderFrameBeforePresent(IDXGISwapChain* swapChain)
    {
        var dev = context.Device;
        var immCtx = context.ImmediateContext;
        if (dev == null || immCtx == null)
        {
            TripFaultFromRenderThread("D3DContext 尚未绑定有效设备或上下文。", null);
            return;
        }

        if (!context.CheckDeviceHealth())
        {
            TripFaultFromRenderThread($"检测到 D3D11 设备移除/丢失 (HRESULT=0x{context.LastDeviceRemovedReason:X8})。", null);
            return;
        }

        // 严禁跨帧缓存主 BackBuffer 纹理或 RTV：每帧 GetBuffer 临时创建并在本帧结束前 Release，
        // 否则游戏切分辨率/全屏时 IDXGISwapChain::ResizeBuffers 会返回 DXGI_ERROR_INVALID_CALL。
        using ComPtr<ID3D11Texture2D> backBuffer = default;
        var hr = swapChain->GetBuffer(0, TerraFXWindows.__uuidof<ID3D11Texture2D>(), (void**)backBuffer.GetAddressOf());
        if (hr.FAILED || backBuffer.Get() == null)
        {
            TripFaultFromRenderThread($"SwapChain->GetBuffer(0) 失败 (HRESULT=0x{hr.Value:X8})。", null);
            return;
        }

        D3D11_TEXTURE2D_DESC bbDesc;
        backBuffer.Get()->GetDesc(&bbDesc);
        if (bbDesc.Width == 0 || bbDesc.Height == 0)
            return;

        context.UpdateFrameDimensions(bbDesc.Width, bbDesc.Height, bbDesc.Format);

        using ComPtr<ID3D11RenderTargetView> backBufferRtv = default;
        hr = dev->CreateRenderTargetView((ID3D11Resource*)backBuffer.Get(), null, backBufferRtv.GetAddressOf());
        if (hr.FAILED || backBufferRtv.Get() == null)
        {
            TripFaultFromRenderThread($"CreateRenderTargetView 失败 (HRESULT=0x{hr.Value:X8})。", null);
            return;
        }

        var nowTs = Stopwatch.GetTimestamp();
        float deltaSeconds = 0f;
        if (lastFrameTimestamp != 0)
        {
            deltaSeconds = (float)((double)(nowTs - lastFrameTimestamp) / Stopwatch.Frequency);
            if (deltaSeconds < 0f) deltaSeconds = 0f;
            else if (deltaSeconds > 0.25f) deltaSeconds = 0.25f;
        }
        lastFrameTimestamp = nowTs;

        // 注意 using 声明顺序（后声明先释放）：
        // 1. RenderStateScope.Dispose 先恢复游戏原有的 RTV/状态（解绑临时 backBufferRtv）；
        // 2. backBufferRtv.Dispose 释放临时 RTV；
        // 3. backBuffer.Dispose 释放临时 BackBuffer 引用。
        using (new RenderStateScope(immCtx, context.FeatureLevel))
        {
            var rtvPtr = backBufferRtv.Get();
            immCtx->OMSetRenderTargets(1, &rtvPtr, null);

            var viewport = new D3D11_VIEWPORT
            {
                TopLeftX = 0f,
                TopLeftY = 0f,
                Width = bbDesc.Width,
                Height = bbDesc.Height,
                MinDepth = 0f,
                MaxDepth = 1f,
            };
            immCtx->RSSetViewports(1, &viewport);

            var scissor = new RECT
            {
                left = 0,
                top = 0,
                right = (int)bbDesc.Width,
                bottom = (int)bbDesc.Height,
            };
            immCtx->RSSetScissorRects(1, &scissor);

            // 清空游戏可能残留的 GS/HS/DS/CS，确保各 Pass 处于干净管线起点
            immCtx->GSSetShader(null, null, 0);
            immCtx->HSSetShader(null, null, 0);
            immCtx->DSSetShader(null, null, 0);
            immCtx->CSSetShader(null, null, 0);

            Registry.RenderAll(context, deltaSeconds);
        }

        if (context.Shaders.HasCompileFailure || Registry.AllEnabledPassesFailedInitialization)
        {
            TripFaultFromRenderThread("着色器编译或全部已启用通道初始化失败，已自动禁用 D3D11 渲染层。", null);
        }
    }

    private void OnResizeBuffers()
    {
        Volatile.Write(ref resizeFlag, 1);
        try
        {
            WaitForInFlightRenders(200);
            context.NotifyResizeBuffers();
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[D3DRenderLayer] 处理 UiBuilder.ResizeBuffers 事件时发生异常。");
        }
        finally
        {
            Volatile.Write(ref resizeFlag, 0);
        }
    }

    private void TripFaultLocked(string reason, Exception? ex)
    {
        Volatile.Write(ref activeFlag, 0);
        Volatile.Write(ref faultedFlag, 1);
        LastFaultReason = reason;

        if (ex != null)
            log.Error(ex, $"[D3DRenderLayer] {reason} — 已自动禁用渲染层。");
        else
            log.Error($"[D3DRenderLayer] {reason} — 已自动禁用渲染层。");

        StopLocked();
        context.DetachDeviceOnly();
    }

    private void TripFaultFromRenderThread(string reason, Exception? ex)
    {
        Volatile.Write(ref activeFlag, 0);
        if (Interlocked.Exchange(ref faultedFlag, 1) != 0)
            return;

        LastFaultReason = reason;
        if (ex != null)
            log.Error(ex, $"[D3DRenderLayer] {reason} — 已触发自动熔断并禁用渲染层。");
        else
            log.Error($"[D3DRenderLayer] {reason} — 已触发自动熔断并禁用渲染层。");

        // 在后台线程异步卸载 Hook，避免在 PresentDetour 自身调用栈内同步等待 inFlightRenderCount 导致死锁
        ThreadPool.QueueUserWorkItem(static state =>
        {
            if (state is D3DRenderLayer layer)
                layer.CleanupAfterFault();
        }, this);
    }

    private void CleanupAfterFault()
    {
        lock (lifecycleLock)
        {
            if (Volatile.Read(ref disposedFlag) != 0 || Volatile.Read(ref faultedFlag) == 0)
                return;

            StopLocked();
            context.DetachDeviceOnly();
        }
    }

    private void WaitForInFlightRenders(int timeoutMs)
    {
        if (Volatile.Read(ref inFlightRenderCount) == 0)
            return;

        var sw = Stopwatch.StartNew();
        var spinner = new SpinWait();
        while (Volatile.Read(ref inFlightRenderCount) > 0 && sw.ElapsedMilliseconds < timeoutMs)
        {
            spinner.SpinOnce();
        }
    }

    public void Dispose()
    {
        lock (lifecycleLock)
        {
            if (Interlocked.Exchange(ref disposedFlag, 1) != 0)
                return;

            StopLocked();
            Registry.Dispose();
            context.Dispose();
        }
    }
}
