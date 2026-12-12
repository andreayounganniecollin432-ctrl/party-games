using System;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NameplateSync.Rendering;

/// <summary>
/// RAII 式 D3D11 ImmediateContext 管线状态保存与恢复作用域。
/// D3D11 的所有 *Get* API 都会对返回的非空 COM 指针执行 AddRef()，
/// 因此本类在 Dispose() 的 finally 中对每个已获取的 COM 指针严格执行 Release()，防止每帧泄漏或锁死 ResizeBuffers。
/// </summary>
public sealed unsafe class RenderStateScope : IDisposable
{
    private const uint MaxRenderTargetSlots = 8;           // D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT
    private const uint MaxViewportAndScissorSlots = 16;    // D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE
    private const uint MaxClassInstances = 256;            // D3D11_SHADER_MAX_INTERFACES
    private const uint ConstantBufferSlots = 14;           // D3D11_COMMONSHADER_CONSTANT_BUFFER_API_SLOT_COUNT
    private const uint ShaderResourceSlots = 32;           // 常用 SRV 槽位 0..31
    private const uint SamplerSlots = 16;                  // D3D11_COMMONSHADER_SAMPLER_SLOT_COUNT

    private enum ShaderStage
    {
        VS,
        PS,
        GS,
        HS,
        DS,
        CS,
    }

    private sealed class ShaderStageState
    {
        public nint Shader;
        public nint[]? ClassInstances;
        public uint ClassInstanceCount;

        public void Capture(ID3D11DeviceContext* ctx, ShaderStage stage)
        {
            uint count = MaxClassInstances;
            nint* tmp = stackalloc nint[(int)MaxClassInstances];
            nint shaderPtr = nint.Zero;

            switch (stage)
            {
                case ShaderStage.VS:
                    ctx->VSGetShader((ID3D11VertexShader**)&shaderPtr, (ID3D11ClassInstance**)tmp, &count);
                    break;
                case ShaderStage.PS:
                    ctx->PSGetShader((ID3D11PixelShader**)&shaderPtr, (ID3D11ClassInstance**)tmp, &count);
                    break;
                case ShaderStage.GS:
                    ctx->GSGetShader((ID3D11GeometryShader**)&shaderPtr, (ID3D11ClassInstance**)tmp, &count);
                    break;
                case ShaderStage.HS:
                    ctx->HSGetShader((ID3D11HullShader**)&shaderPtr, (ID3D11ClassInstance**)tmp, &count);
                    break;
                case ShaderStage.DS:
                    ctx->DSGetShader((ID3D11DomainShader**)&shaderPtr, (ID3D11ClassInstance**)tmp, &count);
                    break;
                case ShaderStage.CS:
                    ctx->CSGetShader((ID3D11ComputeShader**)&shaderPtr, (ID3D11ClassInstance**)tmp, &count);
                    break;
            }

            Shader = shaderPtr;
            var clamped = count > MaxClassInstances ? MaxClassInstances : count;
            ClassInstanceCount = clamped;
            if (clamped > 0)
            {
                ClassInstances = new nint[clamped];
                for (var i = 0; i < (int)clamped; i++)
                {
                    ClassInstances[i] = tmp[i];
                }
            }
        }

        public void Restore(ID3D11DeviceContext* ctx, ShaderStage stage)
        {
            fixed (nint* instPtr = ClassInstances)
            {
                var ppInst = ClassInstanceCount > 0 ? (ID3D11ClassInstance**)instPtr : null;
                switch (stage)
                {
                    case ShaderStage.VS:
                        ctx->VSSetShader((ID3D11VertexShader*)Shader, ppInst, ClassInstanceCount);
                        break;
                    case ShaderStage.PS:
                        ctx->PSSetShader((ID3D11PixelShader*)Shader, ppInst, ClassInstanceCount);
                        break;
                    case ShaderStage.GS:
                        ctx->GSSetShader((ID3D11GeometryShader*)Shader, ppInst, ClassInstanceCount);
                        break;
                    case ShaderStage.HS:
                        ctx->HSSetShader((ID3D11HullShader*)Shader, ppInst, ClassInstanceCount);
                        break;
                    case ShaderStage.DS:
                        ctx->DSSetShader((ID3D11DomainShader*)Shader, ppInst, ClassInstanceCount);
                        break;
                    case ShaderStage.CS:
                        ctx->CSSetShader((ID3D11ComputeShader*)Shader, ppInst, ClassInstanceCount);
                        break;
                }
            }
        }

        public void Release()
        {
            SafeRelease(ref Shader);
            ReleaseArray(ClassInstances);
            ClassInstanceCount = 0;
        }
    }

    private sealed class StageResourceBindings
    {
        public readonly nint[] ConstantBuffers = new nint[ConstantBufferSlots];
        public readonly nint[] ShaderResources = new nint[ShaderResourceSlots];
        public readonly nint[] Samplers = new nint[SamplerSlots];

        public void Capture(ID3D11DeviceContext* ctx, ShaderStage stage)
        {
            fixed (nint* cbPtr = ConstantBuffers)
            fixed (nint* srvPtr = ShaderResources)
            fixed (nint* smpPtr = Samplers)
            {
                switch (stage)
                {
                    case ShaderStage.VS:
                        ctx->VSGetConstantBuffers(0, ConstantBufferSlots, (ID3D11Buffer**)cbPtr);
                        ctx->VSGetShaderResources(0, ShaderResourceSlots, (ID3D11ShaderResourceView**)srvPtr);
                        ctx->VSGetSamplers(0, SamplerSlots, (ID3D11SamplerState**)smpPtr);
                        break;
                    case ShaderStage.PS:
                        ctx->PSGetConstantBuffers(0, ConstantBufferSlots, (ID3D11Buffer**)cbPtr);
                        ctx->PSGetShaderResources(0, ShaderResourceSlots, (ID3D11ShaderResourceView**)srvPtr);
                        ctx->PSGetSamplers(0, SamplerSlots, (ID3D11SamplerState**)smpPtr);
                        break;
                    case ShaderStage.CS:
                        ctx->CSGetConstantBuffers(0, ConstantBufferSlots, (ID3D11Buffer**)cbPtr);
                        ctx->CSGetShaderResources(0, ShaderResourceSlots, (ID3D11ShaderResourceView**)srvPtr);
                        ctx->CSGetSamplers(0, SamplerSlots, (ID3D11SamplerState**)smpPtr);
                        break;
                }
            }
        }

        public void Restore(ID3D11DeviceContext* ctx, ShaderStage stage)
        {
            fixed (nint* cbPtr = ConstantBuffers)
            fixed (nint* srvPtr = ShaderResources)
            fixed (nint* smpPtr = Samplers)
            {
                switch (stage)
                {
                    case ShaderStage.VS:
                        ctx->VSSetConstantBuffers(0, ConstantBufferSlots, (ID3D11Buffer**)cbPtr);
                        ctx->VSSetShaderResources(0, ShaderResourceSlots, (ID3D11ShaderResourceView**)srvPtr);
                        ctx->VSSetSamplers(0, SamplerSlots, (ID3D11SamplerState**)smpPtr);
                        break;
                    case ShaderStage.PS:
                        ctx->PSSetConstantBuffers(0, ConstantBufferSlots, (ID3D11Buffer**)cbPtr);
                        ctx->PSSetShaderResources(0, ShaderResourceSlots, (ID3D11ShaderResourceView**)srvPtr);
                        ctx->PSSetSamplers(0, SamplerSlots, (ID3D11SamplerState**)smpPtr);
                        break;
                    case ShaderStage.CS:
                        ctx->CSSetConstantBuffers(0, ConstantBufferSlots, (ID3D11Buffer**)cbPtr);
                        ctx->CSSetShaderResources(0, ShaderResourceSlots, (ID3D11ShaderResourceView**)srvPtr);
                        ctx->CSSetSamplers(0, SamplerSlots, (ID3D11SamplerState**)smpPtr);
                        break;
                }
            }
        }

        public void Release()
        {
            ReleaseArray(ConstantBuffers);
            ReleaseArray(ShaderResources);
            ReleaseArray(Samplers);
        }
    }

    private readonly ID3D11DeviceContext* context;
    private readonly uint vertexBufferSlotCount;

    // OM 状态（RTVs + DSV + Blend + DepthStencil）
    private readonly nint[] renderTargetViews = new nint[MaxRenderTargetSlots];
    private nint depthStencilView;
    private nint blendState;
    private readonly float[] blendFactor = new float[4];
    private uint sampleMask;
    private nint depthStencilState;
    private uint stencilRef;

    // RS 状态（Rasterizer + Viewports + ScissorRects）
    private nint rasterizerState;
    private readonly D3D11_VIEWPORT[] viewports = new D3D11_VIEWPORT[MaxViewportAndScissorSlots];
    private uint viewportCount;
    private readonly RECT[] scissorRects = new RECT[MaxViewportAndScissorSlots];
    private uint scissorCount;

    // IA 状态（InputLayout + VBs + IB + Topology）
    private nint inputLayout;
    private readonly nint[] vertexBuffers;
    private readonly uint[] vertexBufferStrides;
    private readonly uint[] vertexBufferOffsets;
    private nint indexBuffer;
    private DXGI_FORMAT indexBufferFormat;
    private uint indexBufferOffset;
    private D3D_PRIMITIVE_TOPOLOGY primitiveTopology;

    // 着色器与 ClassInstances（VS/PS/GS/HS/DS/CS）
    private readonly ShaderStageState vsState = new();
    private readonly ShaderStageState psState = new();
    private readonly ShaderStageState gsState = new();
    private readonly ShaderStageState hsState = new();
    private readonly ShaderStageState dsState = new();
    private readonly ShaderStageState csState = new();

    // 常用常量缓冲 / SRV / Sampler 绑定（VS + PS + CS）
    private readonly StageResourceBindings vsBindings = new();
    private readonly StageResourceBindings psBindings = new();
    private readonly StageResourceBindings csBindings = new();

    private bool disposed;

    public RenderStateScope(
        ID3D11DeviceContext* context,
        D3D_FEATURE_LEVEL featureLevel = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0)
    {
        if (context == null)
            throw new ArgumentNullException(nameof(context));

        this.context = context;
        vertexBufferSlotCount = featureLevel >= D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 ? 32u : 16u;
        vertexBuffers = new nint[vertexBufferSlotCount];
        vertexBufferStrides = new uint[vertexBufferSlotCount];
        vertexBufferOffsets = new uint[vertexBufferSlotCount];

        try
        {
            Capture();
        }
        catch
        {
            ReleaseAll();
            disposed = true;
            throw;
        }
    }

    private void Capture()
    {
        // 1. OM RenderTargets + DepthStencilView（避免覆盖掉游戏原有主/离屏目标）
        fixed (nint* rtvPtr = renderTargetViews)
        {
            nint dsvPtr = nint.Zero;
            context->OMGetRenderTargets(MaxRenderTargetSlots, (ID3D11RenderTargetView**)rtvPtr, (ID3D11DepthStencilView**)&dsvPtr);
            depthStencilView = dsvPtr;
        }

        // 2. RS Viewports 与 ScissorRects（保留实际数量与完整数组）
        var vpCount = MaxViewportAndScissorSlots;
        fixed (D3D11_VIEWPORT* vpPtr = viewports)
        {
            context->RSGetViewports(&vpCount, vpPtr);
        }
        viewportCount = vpCount > MaxViewportAndScissorSlots ? MaxViewportAndScissorSlots : vpCount;

        var scCount = MaxViewportAndScissorSlots;
        fixed (RECT* rectPtr = scissorRects)
        {
            context->RSGetScissorRects(&scCount, rectPtr);
        }
        scissorCount = scCount > MaxViewportAndScissorSlots ? MaxViewportAndScissorSlots : scCount;

        // 3. OM BlendState（含 BlendFactor 与 SampleMask）
        fixed (float* bfPtr = blendFactor)
        {
            nint bsPtr = nint.Zero;
            uint mask = 0;
            context->OMGetBlendState((ID3D11BlendState**)&bsPtr, bfPtr, &mask);
            blendState = bsPtr;
            sampleMask = mask;
        }

        // 4. OM DepthStencilState（含 StencilRef）
        {
            nint dssPtr = nint.Zero;
            uint sRef = 0;
            context->OMGetDepthStencilState((ID3D11DepthStencilState**)&dssPtr, &sRef);
            depthStencilState = dssPtr;
            stencilRef = sRef;
        }

        // 5. RS RasterizerState
        {
            nint rsPtr = nint.Zero;
            context->RSGetState((ID3D11RasterizerState**)&rsPtr);
            rasterizerState = rsPtr;
        }

        // 6. IA InputLayout / VertexBuffers / IndexBuffer / PrimitiveTopology
        {
            nint ilPtr = nint.Zero;
            context->IAGetInputLayout((ID3D11InputLayout**)&ilPtr);
            inputLayout = ilPtr;
        }

        fixed (nint* vbPtr = vertexBuffers)
        fixed (uint* stridePtr = vertexBufferStrides)
        fixed (uint* offsetPtr = vertexBufferOffsets)
        {
            context->IAGetVertexBuffers(0, vertexBufferSlotCount, (ID3D11Buffer**)vbPtr, stridePtr, offsetPtr);
        }

        {
            nint ibPtr = nint.Zero;
            DXGI_FORMAT fmt = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;
            uint off = 0;
            context->IAGetIndexBuffer((ID3D11Buffer**)&ibPtr, &fmt, &off);
            indexBuffer = ibPtr;
            indexBufferFormat = fmt;
            indexBufferOffset = off;
        }

        {
            D3D_PRIMITIVE_TOPOLOGY topo = D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_UNDEFINED;
            context->IAGetPrimitiveTopology(&topo);
            primitiveTopology = topo;
        }

        // 7. 各级 Shader 及 ClassInstances（VS/PS/GS/HS/DS/CS）
        vsState.Capture(context, ShaderStage.VS);
        psState.Capture(context, ShaderStage.PS);
        gsState.Capture(context, ShaderStage.GS);
        hsState.Capture(context, ShaderStage.HS);
        dsState.Capture(context, ShaderStage.DS);
        csState.Capture(context, ShaderStage.CS);

        // 8. 常用 ConstantBuffer / SRV / Sampler 槽位
        vsBindings.Capture(context, ShaderStage.VS);
        psBindings.Capture(context, ShaderStage.PS);
        csBindings.Capture(context, ShaderStage.CS);
    }

    private void Restore()
    {
        fixed (nint* rtvPtr = renderTargetViews)
        {
            context->OMSetRenderTargets(MaxRenderTargetSlots, (ID3D11RenderTargetView**)rtvPtr, (ID3D11DepthStencilView*)depthStencilView);
        }

        fixed (D3D11_VIEWPORT* vpPtr = viewports)
        {
            context->RSSetViewports(viewportCount, viewportCount > 0 ? vpPtr : null);
        }

        fixed (RECT* rectPtr = scissorRects)
        {
            context->RSSetScissorRects(scissorCount, scissorCount > 0 ? rectPtr : null);
        }

        fixed (float* bfPtr = blendFactor)
        {
            context->OMSetBlendState((ID3D11BlendState*)blendState, bfPtr, sampleMask);
        }

        context->OMSetDepthStencilState((ID3D11DepthStencilState*)depthStencilState, stencilRef);
        context->RSSetState((ID3D11RasterizerState*)rasterizerState);

        context->IASetInputLayout((ID3D11InputLayout*)inputLayout);
        fixed (nint* vbPtr = vertexBuffers)
        fixed (uint* stridePtr = vertexBufferStrides)
        fixed (uint* offsetPtr = vertexBufferOffsets)
        {
            context->IASetVertexBuffers(0, vertexBufferSlotCount, (ID3D11Buffer**)vbPtr, stridePtr, offsetPtr);
        }

        context->IASetIndexBuffer((ID3D11Buffer*)indexBuffer, indexBufferFormat, indexBufferOffset);
        context->IASetPrimitiveTopology(primitiveTopology);

        vsState.Restore(context, ShaderStage.VS);
        psState.Restore(context, ShaderStage.PS);
        gsState.Restore(context, ShaderStage.GS);
        hsState.Restore(context, ShaderStage.HS);
        dsState.Restore(context, ShaderStage.DS);
        csState.Restore(context, ShaderStage.CS);

        vsBindings.Restore(context, ShaderStage.VS);
        psBindings.Restore(context, ShaderStage.PS);
        csBindings.Restore(context, ShaderStage.CS);
    }

    private void ReleaseAll()
    {
        ReleaseArray(renderTargetViews);
        SafeRelease(ref depthStencilView);
        SafeRelease(ref blendState);
        SafeRelease(ref depthStencilState);
        SafeRelease(ref rasterizerState);
        SafeRelease(ref inputLayout);
        ReleaseArray(vertexBuffers);
        SafeRelease(ref indexBuffer);

        vsState.Release();
        psState.Release();
        gsState.Release();
        hsState.Release();
        dsState.Release();
        csState.Release();

        vsBindings.Release();
        psBindings.Release();
        csBindings.Release();
    }

    private static void SafeRelease(ref nint ptr)
    {
        if (ptr != nint.Zero)
        {
            ((IUnknown*)ptr)->Release();
            ptr = nint.Zero;
        }
    }

    private static void ReleaseArray(nint[]? ptrs)
    {
        if (ptrs == null)
            return;

        for (var i = 0; i < ptrs.Length; i++)
        {
            SafeRelease(ref ptrs[i]);
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        try
        {
            Restore();
        }
        finally
        {
            // Restore 的 Set* 已让 ImmediateContext AddRef 回原引用，此处必须全部 Release 平衡 Get* 产生的引用
            ReleaseAll();
        }
    }
}
