using System.Globalization;
using PvfLib;

namespace DfoServer.GameWorld.Items;

// [amplification const] is a four-column row per level; all four columns are
// the same in the shipped table. Keep the row parser independent from the
// material/upgrade parser so the score model can consume the panel growth only.
internal sealed class AmplificationGrowthCatalog
{
    readonly int[] levels;

    public AmplificationGrowthCatalog(PvfArchive archive) : this(archive.ReadText("etc/amplifyupgrade.etc")) { }

    internal AmplificationGrowthCatalog(string text)
    {
        var values = PvfScript.Block(text, "amplification const")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        if (values.Length == 0 || values.Length % 4 != 0 || values.Any(value => value < 0))
            throw new InvalidDataException("PVF增幅成长表无效");
        var rows = Enumerable.Range(0, values.Length / 4).Select(level => values[level * 4]).ToArray();
        if (rows[0] != 0) throw new InvalidDataException("PVF增幅成长表必须从0级开始");
        // 真实 PVF 在有效等级 0..33 后填充占位 1 会打破单调；只取从 0 级开始的单调非降前缀作为成长档位。
        int valid = 1;
        while (valid < rows.Length && rows[valid] >= rows[valid - 1]) valid++;
        levels = rows[..valid];
    }

    public int Growth(byte level) => level < levels.Length ? levels[level] : levels[^1];
}
