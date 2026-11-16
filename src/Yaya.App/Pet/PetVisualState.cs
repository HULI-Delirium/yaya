namespace Yaya.App.Pet;

/// <summary>
/// 宠物视觉状态。与 Core 的 FocusState 解耦：映射规则在 PetViewModel，
/// 文件名约定在本目录的 PetVisualStateCatalog（换图不改代码的根基）。
/// </summary>
public enum PetVisualState
{
    Healthy = 0,
    Blink = 1,
    WiltA = 2,
    WiltB = 3,
    Weeds = 4,
    Bloom = 5,

    /// <summary>夜间/收尾形态：不改变 Core 状态，只作为覆盖层（23:00–7:00 且无番茄）。</summary>
    Sleep = 6,

    /// <summary>番茄休息形态：浇水/喝水覆盖层（替代只加大摇摆）。</summary>
    Water = 7,
}
