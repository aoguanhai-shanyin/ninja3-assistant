namespace Ninja3Worker;

// Owns the prewarmed models for one Hayabusa activity or replay.
internal sealed class HayabusaVisionSession : IDisposable
{
    private HayabusaVisionSession(HayabusaPlayer player, HayabusaObjectModel attacks)
    {
        Player = player;
        Attacks = attacks;
    }

    public HayabusaPlayer Player { get; }
    public HayabusaObjectModel Attacks { get; }

    public static async Task<HayabusaVisionSession> LoadAsync(string assets, bool offlineCpu,
        CancellationToken cancellationToken = default)
    {
        HayabusaPlayer? player = null;
        HayabusaObjectModel? attacks = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            player = await HayabusaPlayer.Open(assets, offlineCpu);
            cancellationToken.ThrowIfCancellationRequested();
            attacks = await HayabusaObjectModel.OpenAttacks(assets, offlineCpu);
            cancellationToken.ThrowIfCancellationRequested();
            return new(player, attacks);
        }
        catch
        {
            try { attacks?.Dispose(); }
            finally { player?.Dispose(); }
            throw;
        }
    }

    public void Dispose()
    {
        try { Attacks.Dispose(); }
        finally { Player.Dispose(); }
    }
}
