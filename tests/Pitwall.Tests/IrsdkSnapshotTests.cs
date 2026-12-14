using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Pitwall.Sdk;
using Pitwall.Sdk.Native;

namespace Pitwall.Tests;

public class IrsdkSnapshotTests
{
    [Theory]
    [InlineData(-1, 1)]
    [InlineData(6, 1)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(0, 0)]
    [InlineData(0, -1)]
    public void Malformed_variable_bounds_return_defaults_without_reading_outside_the_snapshot(int offset, int count)
    {
        var memory = new FakeMemory("TrackName: First", tick: 1, speed: 10, brake: .1f);
        memory.ConfigureSpeed(offset, count);
        using var client = new IrsdkClient(() => memory, _ => true);
        Assert.True(client.TryConnect());
        Assert.True(client.WaitForData(0));
        Assert.Equal(0, client.GetFloat("Speed"));
        Assert.Empty(client.GetFloatArray("Speed"));
        Assert.Equal(.1f, client.GetFloat("Brake"));
    }

    [Fact]
    public void An_overflowing_array_count_is_rejected_without_allocation()
    {
        var memory = new FakeMemory("TrackName: First", tick: 1, speed: 10, brake: .1f);
        memory.ConfigureSpeed(0, int.MaxValue);
        using var client = new IrsdkClient(() => memory, _ => true);
        Assert.True(client.TryConnect());
        Assert.True(client.WaitForData(0));
        Assert.Empty(client.GetFloatArray("Speed"));
        Assert.Equal(10, client.GetFloat("Speed"));
    }
    [Fact]
    public void Getters_keep_the_accepted_frame_when_the_producer_reuses_the_buffer()
    {
        var memory = new FakeMemory("TrackName: First", tick: 1, speed: 10, brake: 0.1f);
        using var client = new IrsdkClient(() => memory, _ => true);
        Assert.True(client.TryConnect());
        Assert.True(client.WaitForData(0));

        memory.SetFrame(tick: 2, speed: 20, brake: 0.2f);
        Assert.Equal(10, client.GetFloat("Speed"));
        Assert.Equal(0.1f, client.GetFloat("Brake"));
        Assert.Equal(1, client.TickCount);

        Assert.True(client.WaitForData(0));
        Assert.Equal(20, client.GetFloat("Speed"));
        Assert.Equal(0.2f, client.GetFloat("Brake"));
        Assert.Equal(2, client.TickCount);
    }

    [Fact]
    public void A_frame_reused_during_copy_is_retried_before_publication()
    {
        var memory = new FakeMemory("TrackName: First", tick: 1, speed: 10, brake: 0.1f);
        var replaced = false;
        memory.AfterDataCopy = () =>
        {
            if (replaced) return;
            replaced = true;
            memory.SetFrame(tick: 2, speed: 20, brake: 0.2f);
        };
        using var client = new IrsdkClient(() => memory, _ => true);
        Assert.True(client.TryConnect());
        Assert.True(client.WaitForData(0));
        Assert.Equal(2, client.TickCount);
        Assert.Equal(20, client.GetFloat("Speed"));
        Assert.Equal(0.2f, client.GetFloat("Brake"));
        Assert.Equal(2, memory.DataCopies);
    }

    [Fact]
    public void Rejected_copies_do_not_replace_the_last_accepted_frame()
    {
        var memory = new FakeMemory("TrackName: First", tick: 1, speed: 10, brake: 0.1f);
        using var client = new IrsdkClient(() => memory, _ => true);
        Assert.True(client.TryConnect());
        Assert.True(client.WaitForData(0));

        memory.SetFrame(tick: 2, speed: 20, brake: 0.2f);
        memory.AfterDataCopy = () => memory.SetFrame(++memory.ProducerTick, speed: 30, brake: 0.3f);
        Assert.False(client.WaitForData(0));
        Assert.Equal(1, client.TickCount);
        Assert.Equal(10, client.GetFloat("Speed"));
        Assert.Equal(0.1f, client.GetFloat("Brake"));
    }

    [Fact]
    public void Reconnect_accepts_reused_tick_and_session_update_counters()
    {
        var first = new FakeMemory("TrackName: First", tick: 1, speed: 10, brake: 0.1f);
        var second = new FakeMemory("TrackName: Second", tick: 1, speed: 20, brake: 0.2f);
        var memories = new Queue<FakeMemory>([first, second]);
        using var client = new IrsdkClient(() => memories.Dequeue(), _ => true);
        Assert.True(client.TryConnect());
        Assert.True(client.WaitForData(0));
        Assert.Equal("TrackName: First", client.SessionInfoYaml);
        client.Disconnect();
        Assert.Equal("", client.SessionInfoYaml);
        Assert.Equal(-1, client.TickCount);
        Assert.Equal(0, client.GetFloat("Speed"));

        Assert.True(client.TryConnect());
        Assert.True(client.WaitForData(0));
        Assert.Equal("TrackName: Second", client.SessionInfoYaml);
        Assert.Equal(20, client.GetFloat("Speed"));
        Assert.Equal(1, client.TickCount);
        Assert.True(first.Disposed);
    }

    private sealed class FakeMemory : IIrsdkMemory
    {
        private const int DataOffset = 2048;
        private readonly byte[] _bytes = new byte[4096];
        private IrsdkHeader _header;
        public Action? AfterDataCopy { get; set; }
        public int ProducerTick;
        public int DataCopies { get; private set; }
        public bool Disposed { get; private set; }
        public long Capacity => _bytes.Length;

        public FakeMemory(string yaml, int tick, float speed, float brake)
        {
            var yamlBytes = Encoding.Latin1.GetBytes(yaml + '\0');
            yamlBytes.CopyTo(_bytes, 1024);
            _header = new IrsdkHeader
            {
                Version = 2, Status = 1, TickRate = 60, SessionInfoUpdate = 1,
                SessionInfoOffset = 1024, SessionInfoLen = yamlBytes.Length,
                NumVars = 2, VarHeaderOffset = 128, NumBuf = 1, BufLen = 8,
                VarBuf0 = new IrsdkVarBuf { BufOffset = DataOffset }
            };
            WriteVariable(128, "Speed", IrsdkVarType.Float, 0);
            WriteVariable(272, "Brake", IrsdkVarType.Float, 4);
            SetFrame(tick, speed, brake);
        }

        public void SetFrame(int tick, float speed, float brake)
        {
            ProducerTick = tick;
            Write(DataOffset, speed);
            Write(DataOffset + 4, brake);
            _header.VarBuf0.TickCount = tick;
            Write(0, _header);
        }

        private void WriteVariable(int position, string name, IrsdkVarType type, int offset)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_bytes.AsSpan(position), (int)type);
            BinaryPrimitives.WriteInt32LittleEndian(_bytes.AsSpan(position + 4), offset);
            BinaryPrimitives.WriteInt32LittleEndian(_bytes.AsSpan(position + 8), 1);
            Encoding.ASCII.GetBytes(name).CopyTo(_bytes, position + 16);
        }

        public void ConfigureSpeed(int offset, int count)
        {
            WriteVariable(128, "Speed", IrsdkVarType.Float, offset);
            BinaryPrimitives.WriteInt32LittleEndian(_bytes.AsSpan(136), count);
        }

        private void Write<T>(int position, T value) where T : struct =>
            MemoryMarshal.Write(_bytes.AsSpan(position), in value);

        public void Read<T>(long position, out T value) where T : struct =>
            value = MemoryMarshal.Read<T>(_bytes.AsSpan(checked((int)position)));

        public int ReadArray<T>(long position, T[] array, int offset, int count) where T : struct
        {
            var target = MemoryMarshal.AsBytes(array.AsSpan(offset, count));
            _bytes.AsSpan(checked((int)position), target.Length).CopyTo(target);
            if (position == DataOffset)
            {
                DataCopies++;
                AfterDataCopy?.Invoke();
            }
            return count;
        }
        public void Dispose() => Disposed = true;
    }
}
