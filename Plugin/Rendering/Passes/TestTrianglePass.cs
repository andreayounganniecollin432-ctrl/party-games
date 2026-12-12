using System;
using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NameplateSync.Rendering.Passes;

/// <summary>
/// MVP 验证用渲染通道：在屏幕左上角绘制一个半透明三角形。
/// 后续效果层通道（PlatePass、ParticlePass、PostProcessPass）将同样位于 Plugin/Rendering/Passes/ 目录下。
/// </summary>
public sealed unsafe class TestTrianglePass : IRenderPass
{
    private const string VertexShaderName = "TestTriangle.VS";
    private const string PixelShaderName = "TestTriangle.PS";

    private const string VertexShaderHlsl = """
        struct VSInput
        {
            float3 Pos   : POSITION;
            float4 Color : COLOR;
        };

        struct PSInput
        {
            float4 Pos   : SV_POSITION;
            float4 Color : COLOR;
        };

        PSInput VSMain(VSInput input)
        {
            PSInput output;
            output.Pos = float4(input.Pos, 1.0);
            output.Color = input.Color;
            return output;
        }
        """;

    private const string PixelShaderHlsl = """
        struct PSInput
        {
            float4 Pos   : SV_POSITION;
            float4 Color : COLOR;
        };

        float4 PSMain(PSInput input) : SV_TARGET
        {
            return input.Color;
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct TriangleVertex(float x, float y, float z, float r, float g, float b, float a)
    {
        public readonly float X = x;
        public readonly float Y = y;
        public readonly float Z = z;
        public readonly float R = r;
        public readonly float G = g;
        public readonly float B = b;
        public readonly float A = a;
    }

    private readonly IPluginLog log;

    private ComPtr<ID3D11VertexShader> vertexShader;
    private ComPtr<ID3D11PixelShader> pixelShader;
    private ComPtr<ID3D11InputLayout> inputLayout;
    private ComPtr<ID3D11Buffer> vertexBuffer;
    private ComPtr<ID3D11BlendState> alphaBlendState;
    private ComPtr<ID3D11DepthStencilState> depthDisabledState;
    private ComPtr<ID3D11RasterizerState> cullNoneNoScissorState;

    private bool initialized;

    public TestTrianglePass(IPluginLog log)
    {
        this.log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public string Name => "TestTriangle";

    public bool Enabled { get; set; } = true;

    public int Order => 0;

    public bool Initialize(D3DContext ctx)
    {
        if (initialized)
            return true;

        if (ctx == null || !ctx.IsReady || ctx.Device == null)
            return false;

        try
        {
            var device = ctx.Device;
            var useSm5 = ctx.FeatureLevel >= D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0;
            var vsTarget = useSm5 ? "vs_5_0" : "vs_4_0";
            var psTarget = useSm5 ? "ps_5_0" : "ps_4_0";

            var vsPtr = ctx.Shaders.GetOrCreateVertexShader(
                VertexShaderName, device, VertexShaderHlsl, "VSMain", vsTarget, out var vsBytecode);
            if (vsPtr == null || vsBytecode == null || vsBytecode.Length == 0)
            {
                DisposeResources();
                return false;
            }

            var psPtr = ctx.Shaders.GetOrCreatePixelShader(
                PixelShaderName, device, PixelShaderHlsl, "PSMain", psTarget);
            if (psPtr == null)
            {
                DisposeResources();
                return false;
            }

            // 持有独立 COM 引用，确保 Pass Dispose 与 ShaderLibrary 释放顺序互不依赖
            using var vsGuard = new ComPtr<ID3D11VertexShader>(vsPtr);
            using var psGuard = new ComPtr<ID3D11PixelShader>(psPtr);
            vertexShader.Attach(vsGuard.Detach());
            pixelShader.Attach(psGuard.Detach());

            if (!CreateInputLayout(device, vsBytecode) ||
                !CreateVertexBuffer(device) ||
                !CreatePipelineStates(device))
            {
                DisposeResources();
                return false;
            }

            initialized = true;
            return true;
        }
        catch (Exception ex)
        {
            log.Error(ex, "[D3DRenderLayer] TestTrianglePass 初始化异常。");
            DisposeResources();
            return false;
        }
    }

    public void Render(D3DContext ctx, float deltaSeconds)
    {
        if (!initialized || ctx == null || !ctx.IsReady || !ctx.HasValidSize)
            return;

        var immCtx = ctx.ImmediateContext;
        if (immCtx == null)
            return;

        // 显式设置 AlphaBlend、DepthDisable、CullNone、无 Scissor，避免受游戏残留管线状态影响
        float* blendFactor = stackalloc float[4];
        blendFactor[0] = 0f;
        blendFactor[1] = 0f;
        blendFactor[2] = 0f;
        blendFactor[3] = 0f;
        immCtx->OMSetBlendState(alphaBlendState.Get(), blendFactor, 0xFFFFFFFFu);
        immCtx->OMSetDepthStencilState(depthDisabledState.Get(), 0u);
        immCtx->RSSetState(cullNoneNoScissorState.Get());

        var vb = vertexBuffer.Get();
        var stride = (uint)sizeof(TriangleVertex);
        var offset = 0u;
        immCtx->IASetInputLayout(inputLayout.Get());
        immCtx->IASetVertexBuffers(0u, 1u, &vb, &stride, &offset);
        immCtx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

        immCtx->VSSetShader(vertexShader.Get(), null, 0u);
        immCtx->PSSetShader(pixelShader.Get(), null, 0u);

        immCtx->Draw(3u, 0u);
    }

    private bool CreateInputLayout(ID3D11Device* device, byte[] vsBytecode)
    {
        D3D11_INPUT_ELEMENT_DESC* elements = stackalloc D3D11_INPUT_ELEMENT_DESC[2];

        fixed (byte* posSemantic = "POSITION\0"u8)
        fixed (byte* colorSemantic = "COLOR\0"u8)
        fixed (byte* bytecodePtr = vsBytecode)
        {
            elements[0] = new D3D11_INPUT_ELEMENT_DESC
            {
                SemanticName = (sbyte*)posSemantic,
                SemanticIndex = 0u,
                Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT,
                InputSlot = 0u,
                AlignedByteOffset = 0u,
                InputSlotClass = D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_VERTEX_DATA,
                InstanceDataStepRate = 0u,
            };

            elements[1] = new D3D11_INPUT_ELEMENT_DESC
            {
                SemanticName = (sbyte*)colorSemantic,
                SemanticIndex = 0u,
                Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
                InputSlot = 0u,
                AlignedByteOffset = 12u,
                InputSlotClass = D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_VERTEX_DATA,
                InstanceDataStepRate = 0u,
            };

            var hr = device->CreateInputLayout(
                elements,
                2u,
                bytecodePtr,
                (nuint)vsBytecode.Length,
                inputLayout.GetAddressOf());

            if (hr.FAILED || inputLayout.Get() == null)
            {
                log.Error($"[D3DRenderLayer] TestTrianglePass CreateInputLayout 失败: HRESULT=0x{hr.Value:X8}");
                return false;
            }
        }

        return true;
    }

    private bool CreateVertexBuffer(ID3D11Device* device)
    {
        // 左上角半透明测试三角（NDC: x in [-0.96, -0.76], y in [0.64, 0.94]）
        var vertices = stackalloc TriangleVertex[3];
        vertices[0] = new TriangleVertex(-0.96f, 0.94f, 0f, 1.00f, 0.38f, 0.88f, 0.48f);
        vertices[1] = new TriangleVertex(-0.76f, 0.94f, 0f, 0.42f, 0.85f, 1.00f, 0.48f);
        vertices[2] = new TriangleVertex(-0.96f, 0.64f, 0f, 0.65f, 0.35f, 1.00f, 0.48f);

        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(sizeof(TriangleVertex) * 3),
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
            CPUAccessFlags = 0u,
            MiscFlags = 0u,
            StructureByteStride = 0u,
        };

        var initData = new D3D11_SUBRESOURCE_DATA
        {
            pSysMem = vertices,
            SysMemPitch = 0u,
            SysMemSlicePitch = 0u,
        };

        var hr = device->CreateBuffer(&desc, &initData, vertexBuffer.GetAddressOf());
        if (hr.FAILED || vertexBuffer.Get() == null)
        {
            log.Error($"[D3DRenderLayer] TestTrianglePass CreateBuffer 失败: HRESULT=0x{hr.Value:X8}");
            return false;
        }

        return true;
    }

    private bool CreatePipelineStates(ID3D11Device* device)
    {
        var blendDesc = D3D11_BLEND_DESC.DEFAULT;
        blendDesc.AlphaToCoverageEnable = BOOL.FALSE;
        blendDesc.IndependentBlendEnable = BOOL.FALSE;
        blendDesc.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
        {
            BlendEnable = BOOL.TRUE,
            SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA,
            DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
            BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
            DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
            BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
        };

        var hr = device->CreateBlendState(&blendDesc, alphaBlendState.GetAddressOf());
        if (hr.FAILED || alphaBlendState.Get() == null)
        {
            log.Error($"[D3DRenderLayer] TestTrianglePass CreateBlendState 失败: HRESULT=0x{hr.Value:X8}");
            return false;
        }

        var depthDesc = D3D11_DEPTH_STENCIL_DESC.DEFAULT;
        depthDesc.DepthEnable = BOOL.FALSE;
        depthDesc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO;
        depthDesc.DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS;
        depthDesc.StencilEnable = BOOL.FALSE;

        hr = device->CreateDepthStencilState(&depthDesc, depthDisabledState.GetAddressOf());
        if (hr.FAILED || depthDisabledState.Get() == null)
        {
            log.Error($"[D3DRenderLayer] TestTrianglePass CreateDepthStencilState 失败: HRESULT=0x{hr.Value:X8}");
            return false;
        }

        var rsDesc = D3D11_RASTERIZER_DESC.DEFAULT;
        rsDesc.FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID;
        rsDesc.CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE;
        rsDesc.DepthClipEnable = BOOL.TRUE;
        rsDesc.ScissorEnable = BOOL.FALSE;
        rsDesc.MultisampleEnable = BOOL.FALSE;
        rsDesc.AntialiasedLineEnable = BOOL.FALSE;

        hr = device->CreateRasterizerState(&rsDesc, cullNoneNoScissorState.GetAddressOf());
        if (hr.FAILED || cullNoneNoScissorState.Get() == null)
        {
            log.Error($"[D3DRenderLayer] TestTrianglePass CreateRasterizerState 失败: HRESULT=0x{hr.Value:X8}");
            return false;
        }

        return true;
    }

    private void DisposeResources()
    {
        initialized = false;
        cullNoneNoScissorState.Dispose();
        depthDisabledState.Dispose();
        alphaBlendState.Dispose();
        vertexBuffer.Dispose();
        inputLayout.Dispose();
        pixelShader.Dispose();
        vertexShader.Dispose();
    }

    public void Dispose()
    {
        DisposeResources();
    }
}
