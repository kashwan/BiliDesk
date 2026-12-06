namespace BiliDesk.Models;

/// <summary>外观模式</summary>
public enum AppTheme
{
    System,
    Light,
    Dark
}

/// <summary>
/// 窗口背景材质变体(2026-10-06 新增)。
///
/// ★★★ 为什么做这个而不是"模糊度": 系统**没有**任何 API 能改模糊半径
///   (模糊半径是 DWM 写死的内部常量, 唯一能改的办法是注入 dwm.exe hook 私有符号, 普通应用做不到)。
///   而"用哪种材质"是**官方开放**的 —— <c>DWMWA_SYSTEMBACKDROP_TYPE</c> 就是这个选择器。
///   这是唯一既真实、又观感差异明显的可控项, 所以把这一层开放给用户。
///
/// ★ 枚举值**直接等于** DWMWA_SYSTEMBACKDROP_TYPE 的取值(DWMSBT_*), 下发时不做映射 ——
///   少一层转换就少一处能写错的地方。★ 别改这些数字。
/// </summary>
public enum BackdropMaterial
{
    /// <summary>无材质: 窗口保持全透明(不申请任何 DWM 材质, 桌面直接透出、不模糊)。</summary>
    None = 1,

    /// <summary>
    /// 云母(Mica, 2)。★ 它是**不透明**的: 只采样一次桌面壁纸、且**从不透出后面的窗口**。
    /// 所以选它等于放弃"透出桌面"这个效果, 换来的是更沉稳的壁纸色调。
    /// </summary>
    Mica = 2,

    /// <summary>亚克力(Acrylic, 3) —— 默认。真·半透明磨砂, 实时透出桌面内容。</summary>
    Acrylic = 3,

    /// <summary>云母 Alt / 标签页材质(Tabbed, 4)。同样是壁纸基调的不透明材质, 层次比云母更平。</summary>
    MicaAlt = 4
}
