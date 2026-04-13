using Lumina.Excel.Sheets;

namespace LocalWorld.Viewport;

/// <summary>
/// Resolves a BNpcBase row to the MDL file path for its body model.
/// Phase 1 supports Type=2 (Monster) and Type=3 (Demihuman) only.
/// </summary>
public static class MdlPathResolver
{
    public static string? Resolve(BNpcBase row)
    {
        var mc = row.ModelChara.Value;
        return mc.Type switch
        {
            2 => $"chara/monster/m{mc.Model:D4}/obj/body/b{mc.Base:D4}/model/m{mc.Model:D4}b{mc.Base:D4}.mdl",
            3 => $"chara/demihuman/d{mc.Model:D4}/obj/body/b{mc.Base:D4}/model/d{mc.Model:D4}b{mc.Base:D4}.mdl",
            _ => null,
        };
    }

    public static string ModelTypeName(byte type) => type switch
    {
        1 => "Humanoid",
        2 => "Monster",
        3 => "Demihuman",
        _ => $"Type {type}",
    };
}
