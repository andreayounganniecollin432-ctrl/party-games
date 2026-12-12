using System;

namespace NameplateSync.Rendering;

/// <summary>
/// D3D11 渲染通道接口。
/// 后续效果层通道（PlatePass、ParticlePass、PostProcessPass）也将实现此接口并放入 Plugin/Rendering/Passes/。
/// </summary>
public interface IRenderPass : IDisposable
{
    /// <summary>通道唯一名称（用于日志与开关控制）。</summary>
    string Name { get; }

    /// <summary>是否启用当前通道。</summary>
    bool Enabled { get; set; }

    /// <summary>执行顺序，数值越小越先执行。</summary>
    int Order { get; }

    /// <summary>
    /// 初始化通道所需 GPU 资源；失败时应自行清理并返回 false，绝不向外抛异常。
    /// </summary>
    bool Initialize(D3DContext ctx);

    /// <summary>
    /// 在 Present 前的 D3D11 阶段执行本通道绘制。
    /// </summary>
    void Render(D3DContext ctx, float deltaSeconds);
}
