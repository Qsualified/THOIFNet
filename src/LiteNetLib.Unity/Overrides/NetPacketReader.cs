using System.Diagnostics;
using LiteNetLib.Utils;

namespace LiteNetLib
{
    public sealed class NetPacketReader : NetDataReader
    {
        private NetPacket _packet;
        private readonly LiteNetManager _manager;
        private readonly NetEvent _evt;

        /// <summary>Socket receive timestamp in Stopwatch ticks.</summary>
        public long SocketReceiveTimestamp => _packet.Timestamp;

        /// <summary>Receive event enqueue timestamp in Stopwatch ticks.</summary>
        public long ReceiveEventTimestamp { get; private set; }

        internal NetPacketReader(LiteNetManager manager, NetEvent evt)
        {
            _manager = manager;
            _evt = evt;
        }

        internal void SetSource(NetPacket packet, int headerSize)
        {
            if (packet == null)
                return;
            _packet = packet;
            ReceiveEventTimestamp = Stopwatch.GetTimestamp();
            _data = packet.RawData;
            _position = headerSize;
            _offset = headerSize;
            _dataSize = packet.Size;
        }

        internal void RecycleInternal()
        {
            Clear();
            if (_packet != null)
                _manager.PoolRecycle(_packet);
            _packet = null;
            _manager.RecycleEvent(_evt);
        }

        public void Recycle()
        {
            if (_manager.AutoRecycle)
                return;
            RecycleInternal();
        }
    }
}
