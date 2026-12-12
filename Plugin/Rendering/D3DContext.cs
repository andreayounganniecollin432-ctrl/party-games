using System;
using Dalamud.Plugin.Services;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NameplateSync.Rendering;

/// <summary>
/// 封装 D3D11 设备、立即上下文与当前 SwapChain 尺寸信息，供各 RenderPass 使用。
/// 对外不暴露任何裸 COM 指针，仅暴露只读状态属性与受控能力（如着色器库）。
/// </summary>
public sealed unsafe class D3DContext : IDisposable
{
    private ComPtr<ID3D11Device> device;
    private ComPtr<ID3D11DeviceContext> immediateContext;
    private bool disposed;

    public D3DContext(IPluginLog log)
    {
        Log = log ?? throw new ArgumentNullException(nameof(log));
        Shaders = new ShaderLibrary(log);
    }

    /// <summary>当前 BackBuffer 宽度（像素）。</summary>
    public uint Width { get; private set; }

    /// <summary>当前 BackBuffer 高度（像素）。</summary>
    public uint Height { get; private set; }

    /// <summary>上一次记录的 BackBuffer 宽度（像素）。</summary>
    public uint PreviousWidth { get; private set; }

    /// <summary>上一次记录的 BackBuffer 高度（像素）。</summary>
    public uint PreviousHeight { get; private set; }

    /// <summary>当前帧是否检测到 SwapChain 尺寸或格式变更。</summary>
    public bool SizeChanged { get; private set; }

    /// <summary>当前是否存在有效的非零渲染尺寸。</summary>
    public bool HasValidSize => Width > 0 && Height > 0;

    /// <summary>当前视口宽高比。</summary>
    public float AspectRatio => Height > 0 ? (float)Width / Height : 1f;

    /// <summary>当前主 BackBuffer 像素格式。</summary>
    public DXGI_FORMAT BackBufferFormat { get; private set; }

    /// <summary>D3D11 特性级别。</summary>
    public D3D_FEATURE_LEVEL FeatureLevel { get; private set; }

    /// <summary>最近一次 GetDeviceRemovedReason 返回的 HRESULT 值（0 表示正常）。</summary>
    public int LastDeviceRemovedReason { get; private set; }

    /// <summary>当前 D3D11 设备是否健康（未丢失/未移除）。</summary>
    public bool IsDeviceHealthy { get; private set; }

    /// <summary>上下文是否已绑定有效设备与立即上下文。</summary>
    public bool IsReady => !disposed && device.Get() != null && immediateContext.Get() != null;

    /// <summary>运行时 HLSL 着色器编译与缓存库。</summary>
    public ShaderLibrary Shaders { get; }

    /// <summary>插件日志接口。</summary>
    public IPluginLog Log { get; }

    internal ID3D11Device* Device => disposed ? null : device.Get();

    internal ID3D11DeviceContext* ImmediateContext => disposed ? null : immediateContext.Get();

    /// <summary>
    /// 绑定并持有 D3D11 设备及 ImmediateContext 引用（不持有 SwapChain BackBuffer）。
    /// </summary>
    internal bool AttachDevice(ID3D11Device* d3dDevice)
    {
        if (disposed || d3dDevice == null)
            return false;

        if (device.Get() == d3dDevice && immediateContext.Get() != null)
            return CheckDeviceHealth();

        DetachDeviceOnly();

        using var devPtr = new ComPtr<ID3D11Device>(d3dDevice);
        using ComPtr<ID3D11DeviceContext> ctxPtr = default;
        d3dDevice->GetImmediateContext(ctxPtr.GetAddressOf());
        if (ctxPtr.Get() == null)
        {
            Log.Error("[D3DRenderLayer] 获取 ID3D11DeviceContext 失败。");
            IsDeviceHealthy = false;
            return false;
        }

        device.Attach(devPtr.Detach());
        immediateContext.Attach(ctxPtr.Detach());
        FeatureLevel = d3dDevice->GetFeatureLevel();

        return CheckDeviceHealth();
    }

    /// <summary>
    /// 检查设备移除/丢失状态；非 S_OK 时标记不健康并返回 false。
    /// </summary>
    public bool CheckDeviceHealth()
    {
        if (disposed || device.Get() == null)
        {
            IsDeviceHealthy = false;
            return false;
        }

        var reason = device.Get()->GetDeviceRemovedReason();
        LastDeviceRemovedReason = reason.Value;
        IsDeviceHealthy = reason.SUCCEEDED && reason.Value == 0;
        return IsDeviceHealthy;
    }

    /// <summary>
    /// 更新本帧 SwapChain BackBuffer 尺寸与格式，并计算是否发生尺寸变更。
    /// </summary>
    internal void UpdateFrameDimensions(uint width, uint height, DXGI_FORMAT format)
    {
        var changed = width != Width || height != Height || format != BackBufferFormat;
        if (changed)
        {
            PreviousWidth = Width;
            PreviousHeight = Height;
            Width = width;
            Height = height;
            BackBufferFormat = format;
        }

        SizeChanged = changed;
    }

    /// <summary>
    /// 在 IDXGISwapChain::ResizeBuffers 触发前清零缓存尺寸并标记需要重检尺寸。
    /// </summary>
    internal void NotifyResizeBuffers()
    {
        PreviousWidth = Width;
        PreviousHeight = Height;
        Width = 0;
        Height = 0;
        BackBufferFormat = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;
        SizeChanged = true;
    }

    internal void DetachDeviceOnly()
    {
        Shaders.Clear();
        immediateContext.Dispose();
        device.Dispose();
        Width = 0;
        Height = 0;
        PreviousWidth = 0;
        PreviousHeight = 0;
        BackBufferFormat = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;
        FeatureLevel = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_1_0_GENERIC;
        SizeChanged = false;
        IsDeviceHealthy = false;
        LastDeviceRemovedReason = 0;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        DetachDeviceOnly();
        Shaders.Dispose();
    }
}
