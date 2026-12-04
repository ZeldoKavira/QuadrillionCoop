namespace QCoop.Sync
{
    // First byte of every MsgType.Game payload (after the sender id).
    internal enum GameKind : byte
    {
        Snapshot = 1,       // host -> joiner: int length, World.bin bytes
        Carrots = 2,        // any: string managerId, int n, n x (int persistentId, int fieldId) - pulled out of the ground
        CoinDelta = 3,      // client -> host: int seq, double delta
        Balance = 4,        // host -> all: double coins, byte n, n x (byte player, int ackedSeq)
        Ready = 5,          // client -> host: loaded the host's world
    }
}
