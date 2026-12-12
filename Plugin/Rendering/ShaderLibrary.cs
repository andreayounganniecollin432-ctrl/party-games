using System;
using System.Collections.Generic;
using System.Text;
using Dalamud.Plugin.Services;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NameplateSync.Rendering;

/// <summary>
/// 运行时 HLSL 着色器编译与缓存库（基于 TerraFX DirectX.D3DCompile / d3dcompiler_47.dll）。
/// 支持按名称缓存 DXBC 字节码与 D3D11 着色器对象，并在释放或重置时统一 Release COM 资源。
/// </summary>
public sealed unsafe class ShaderLibrary : IDisposable
{
    private const uint D3DCompileEnableStrictness = 1u << 11;

    private readonly record struct CachedVertexShader(nint ShaderPtr, byte[] Bytecode);

    private readonly IPluginLog log;
    private readonly object syncLock = new();
    private readonly Dictionary<string, byte[]> bytecodeCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedVertexShader> vertexShaderCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, nint> pixelShaderCache = new(StringComparer.Ordinal);

    private bool disposed;

    public ShaderLibrary(IPluginLog log)
    {
        this.log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>自上次重置以来是否发生过编译或创建着色器失败。</summary>
    public bool HasCompileFailure { get; private set; }

    /// <summary>重置失败状态标志（用于重启或恢复渲染层时）。</summary>
    internal void ResetFailureState()
    {
        lock (syncLock)
        {
            HasCompileFailure = false;
        }
    }

    /// <summary>
    /// 按 name 编译并缓存 HLSL 字节码；失败时记录日志并返回 null，绝不抛异常。
    /// </summary>
    public byte[]? GetOrCompileBytecode(string name, string hlslSource, string entryPoint, string target)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(hlslSource) ||
            string.IsNullOrWhiteSpace(entryPoint) ||
            string.IsNullOrWhiteSpace(target))
        {
            log.Error("[D3DRenderLayer] ShaderLibrary 参数无效，无法编译空着色器。");
            HasCompileFailure = true;
            return null;
        }

        lock (syncLock)
        {
            if (disposed)
                return null;

            if (bytecodeCache.TryGetValue(name, out var cached))
                return cached;

            var compiled = CompileHlslInternal(name, hlslSource, entryPoint, target);
            if (compiled == null)
            {
                HasCompileFailure = true;
                return null;
            }

            bytecodeCache[name] = compiled;
            return compiled;
        }
    }

    /// <summary>
    /// 按 name 获取或创建顶点着色器；返回指针由 ShaderLibrary 持有，调用方若跨库生命周期保存需自行 AddRef。
    /// </summary>
    internal ID3D11VertexShader* GetOrCreateVertexShader(
        string name,
        ID3D11Device* device,
        string hlslSource,
        string entryPoint,
        string target,
        out byte[]? bytecode)
    {
        bytecode = null;
        if (device == null)
        {
            HasCompileFailure = true;
            return null;
        }

        lock (syncLock)
        {
            if (disposed)
                return null;

            if (vertexShaderCache.TryGetValue(name, out var cached))
            {
                bytecode = cached.Bytecode;
                return (ID3D11VertexShader*)cached.ShaderPtr;
            }

            bytecode = GetOrCompileBytecodeLocked(name, hlslSource, entryPoint, target);
            if (bytecode == null)
                return null;

            try
            {
                using ComPtr<ID3D11VertexShader> shader = default;
                fixed (byte* codePtr = bytecode)
                {
                    var hr = device->CreateVertexShader(
                        codePtr,
                        (nuint)bytecode.Length,
                        null,
                        shader.GetAddressOf());

                    if (hr.FAILED || shader.Get() == null)
                    {
                        log.Error($"[D3DRenderLayer] CreateVertexShader({name}) 失败: HRESULT=0x{hr.Value:X8}");
                        HasCompileFailure = true;
                        return null;
                    }
                }

                var raw = shader.Detach();
                vertexShaderCache[name] = new CachedVertexShader((nint)raw, bytecode);
                return raw;
            }
            catch (Exception ex)
            {
                log.Error(ex, $"[D3DRenderLayer] CreateVertexShader({name}) 发生异常");
                HasCompileFailure = true;
                return null;
            }
        }
    }

    /// <summary>
    /// 按 name 获取或创建像素着色器；返回指针由 ShaderLibrary 持有，调用方若跨库生命周期保存需自行 AddRef。
    /// </summary>
    internal ID3D11PixelShader* GetOrCreatePixelShader(
        string name,
        ID3D11Device* device,
        string hlslSource,
        string entryPoint,
        string target)
    {
        if (device == null)
        {
            HasCompileFailure = true;
            return null;
        }

        lock (syncLock)
        {
            if (disposed)
                return null;

            if (pixelShaderCache.TryGetValue(name, out var cachedPtr))
                return (ID3D11PixelShader*)cachedPtr;

            var bytecode = GetOrCompileBytecodeLocked(name, hlslSource, entryPoint, target);
            if (bytecode == null)
                return null;

            try
            {
                using ComPtr<ID3D11PixelShader> shader = default;
                fixed (byte* codePtr = bytecode)
                {
                    var hr = device->CreatePixelShader(
                        codePtr,
                        (nuint)bytecode.Length,
                        null,
                        shader.GetAddressOf());

                    if (hr.FAILED || shader.Get() == null)
                    {
                        log.Error($"[D3DRenderLayer] CreatePixelShader({name}) 失败: HRESULT=0x{hr.Value:X8}");
                        HasCompileFailure = true;
                        return null;
                    }
                }

                var raw = shader.Detach();
                pixelShaderCache[name] = (nint)raw;
                return raw;
            }
            catch (Exception ex)
            {
                log.Error(ex, $"[D3DRenderLayer] CreatePixelShader({name}) 发生异常");
                HasCompileFailure = true;
                return null;
            }
        }
    }

    /// <summary>释放所有已缓存的 GPU 着色器对象并清空缓存。</summary>
    public void Clear()
    {
        lock (syncLock)
        {
            ReleaseCachedShadersLocked();
            bytecodeCache.Clear();
        }
    }

    public void Dispose()
    {
        lock (syncLock)
        {
            if (disposed)
                return;

            disposed = true;
            ReleaseCachedShadersLocked();
            bytecodeCache.Clear();
        }
    }

    private byte[]? GetOrCompileBytecodeLocked(string name, string hlslSource, string entryPoint, string target)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(hlslSource) ||
            string.IsNullOrWhiteSpace(entryPoint) ||
            string.IsNullOrWhiteSpace(target))
        {
            log.Error("[D3DRenderLayer] ShaderLibrary 参数无效，无法编译空着色器。");
            HasCompileFailure = true;
            return null;
        }

        if (bytecodeCache.TryGetValue(name, out var cached))
            return cached;

        var compiled = CompileHlslInternal(name, hlslSource, entryPoint, target);
        if (compiled == null)
        {
            HasCompileFailure = true;
            return null;
        }

        bytecodeCache[name] = compiled;
        return compiled;
    }

    private byte[]? CompileHlslInternal(string name, string hlslSource, string entryPoint, string target)
    {
        using ComPtr<ID3DBlob> codeBlob = default;
        using ComPtr<ID3DBlob> errorBlob = default;

        try
        {
            var sourceBytes = Encoding.UTF8.GetBytes(hlslSource);
            var nameBytes = ToNullTerminatedUtf8(name);
            var entryBytes = ToNullTerminatedUtf8(entryPoint);
            var targetBytes = ToNullTerminatedUtf8(target);

            HRESULT hr;
            fixed (byte* srcPtr = sourceBytes)
            fixed (byte* namePtr = nameBytes)
            fixed (byte* entryPtr = entryBytes)
            fixed (byte* targetPtr = targetBytes)
            {
                hr = DirectX.D3DCompile(
                    srcPtr,
                    (nuint)sourceBytes.Length,
                    (sbyte*)namePtr,
                    null,
                    null,
                    (sbyte*)entryPtr,
                    (sbyte*)targetPtr,
                    D3DCompileEnableStrictness,
                    0u,
                    codeBlob.GetAddressOf(),
                    errorBlob.GetAddressOf());
            }

            var errorMsg = ReadBlobMessage(errorBlob.Get());
            if (hr.FAILED || codeBlob.Get() == null)
            {
                log.Error($"[D3DRenderLayer] 编译着色器 {name} ({entryPoint}/{target}) 失败: HRESULT=0x{hr.Value:X8}, 信息={errorMsg ?? "无"}");
                return null;
            }

            if (!string.IsNullOrEmpty(errorMsg))
            {
                log.Debug($"[D3DRenderLayer] 编译着色器 {name} 警告: {errorMsg}");
            }

            var size = checked((int)codeBlob.Get()->GetBufferSize());
            var ptr = codeBlob.Get()->GetBufferPointer();
            if (size <= 0 || ptr == null)
            {
                log.Error($"[D3DRenderLayer] 着色器 {name} 编译产出空字节码。");
                return null;
            }

            var result = new byte[size];
            new ReadOnlySpan<byte>(ptr, size).CopyTo(result);
            return result;
        }
        catch (DllNotFoundException ex)
        {
            log.Error(ex, $"[D3DRenderLayer] 缺少 d3dcompiler_47.dll，无法编译着色器 {name}");
            return null;
        }
        catch (EntryPointNotFoundException ex)
        {
            log.Error(ex, $"[D3DRenderLayer] d3dcompiler 入口点缺失，无法编译着色器 {name}");
            return null;
        }
        catch (BadImageFormatException ex)
        {
            log.Error(ex, $"[D3DRenderLayer] d3dcompiler_47.dll 架构不匹配，无法编译着色器 {name}");
            return null;
        }
        catch (Exception ex)
        {
            log.Error(ex, $"[D3DRenderLayer] 编译着色器 {name} 时发生未知异常");
            return null;
        }
    }

    private void ReleaseCachedShadersLocked()
    {
        foreach (var item in vertexShaderCache.Values)
        {
            if (item.ShaderPtr != nint.Zero)
            {
                ((IUnknown*)item.ShaderPtr)->Release();
            }
        }
        vertexShaderCache.Clear();

        foreach (var ptr in pixelShaderCache.Values)
        {
            if (ptr != nint.Zero)
            {
                ((IUnknown*)ptr)->Release();
            }
        }
        pixelShaderCache.Clear();
    }

    private static byte[] ToNullTerminatedUtf8(string value) => Encoding.UTF8.GetBytes(value + '\0');

    private static string? ReadBlobMessage(ID3DBlob* blob)
    {
        if (blob == null)
            return null;

        var size = (int)blob->GetBufferSize();
        var ptr = blob->GetBufferPointer();
        if (size <= 0 || ptr == null)
            return null;

        return Encoding.UTF8.GetString((byte*)ptr, size).TrimEnd('\0', '\r', '\n', ' ');
    }
}
