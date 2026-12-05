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
        WorldState = 6,     // any: int n, n x (string key, string value) - see WorldState
        Robots = 7,         // host -> all: int n, n x (string saveId, Vector3 pos, Quaternion rot)
        Loose = 8,          // any: string managerId, int adds, adds x (pid, field, pos, rot, scale), int removes, removes x pid
        Replant = 9,        // any: someone pulled a replant lever
        Boxes = 10,         // any: byte op + payload, see BoxSync
        Buff = 11,          // any: int BonusType, float value, float duration - a fountain drink
        CarrotHealth = 12,  // any: string managerId, int n, n x (int chunkX, int chunkY, int persistentId, float health)
        StatDelta = 14,     // client -> host: byte stat (1 keys, 2 mandragoras, 3 souls), int seq, double delta
        StatBalance = 15,   // host -> all: byte stat, double value, byte n, n x (byte player, int ackedSeq)
        Reconcile = 16,     // any: byte op, string managerId, ... - see Reconcile
        Version = 17,       // any: string mod version - sent on attach; an older side updates itself
        Log = 18,           // client -> host: string line for the host's log (diagnostics)
        RobotCommand = 19,  // any: byte op (0 beacon placed, 1 bring robots - to the host), Vector3 position
        Achievement = 20,   // any: byte op (0 unlocked: string uid, 1 list: int n, n x uid)
        Waypoint = 21,      // any: byte op (0 add: Vector3, string label; 1 clear)
        RobotCarry = 13,    // client -> host: byte op, string saveId, Vector3 pos, Quaternion rot (+ release: bool onPlatform, Vector3 platformPos)
    }
}
