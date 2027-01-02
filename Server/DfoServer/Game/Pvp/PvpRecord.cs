using DfoServer.Game.Accounts;
using DfoServer.Game.Social;

namespace DfoServer.Game.Pvp;

internal sealed record PvpRecordStatistics(int Wins, int Losses, int Draws,
    byte RecentWins, byte RecentLosses, byte RecentDraws, int WinStreak, int HighestWinStreak)
{
    internal static readonly PvpRecordStatistics Empty = new(0, 0, 0, 0, 0, 0, 0, 0);
}

internal interface IPvpRecordStore
{
    PvpRecordStatistics ReadPvpRecord(AccountOwners.Lease owner, ushort characterId);
    PvpJobRecord[] ReadPvpJobRecords(AccountOwners.Lease owner, ushort characterId);
}

internal readonly record struct PvpJobRecord(byte Job, int Wins, int Losses, int Draws);

internal sealed record PvpRecordSnapshot(ushort CharacterId, byte View, bool Self, PvpRecordStatistics Statistics)
{
    internal PvpDisplayGrade Grade { get; init; }
    internal PvpJobRecord[] Jobs { get; init; } = [];
}

// 当前服务端的个人匹配记录归当前赛季；没有历史赛季来源时不把当前记录重复投影到旧页。
internal sealed class PvpRecordQuery(IPvpRecordStore store, IPvpTotalTeamStore teams)
{
    internal PvpRecordSnapshot? Capture(SocialActor target, ushort expectedCharacterId, byte view, bool self, int memberIndex)
    {
        if (view is < 2 or > 6 || memberIndex is < -1 or > 2 || target.Character.Id != expectedCharacterId) return null;
        try
        {
            return target.Execute<PvpRecordSnapshot?>(() =>
            {
                if (memberIndex >= 0 && (teams.ReadPvpTotalTeam(target.Owner) is not { } team ||
                    team.Characters[memberIndex] != target.Character.Id)) return null;
                if (view != 6) return new PvpRecordSnapshot(expectedCharacterId, view, self, PvpRecordStatistics.Empty);
                return new PvpRecordSnapshot(expectedCharacterId, view, self, store.ReadPvpRecord(target.Owner, expectedCharacterId))
                {
                    Grade = target.Session.ReadPvpGrade(target.Character),
                    Jobs = self ? store.ReadPvpJobRecords(target.Owner, expectedCharacterId) : []
                };
            });
        }
        catch (InvalidOperationException) when (!target.IsCurrent()) { return null; }
    }
}
