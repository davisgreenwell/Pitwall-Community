using System.IO.MemoryMappedFiles;

namespace Pitwall.Sdk;

internal interface IIrsdkMemory : IDisposable
{
    long Capacity { get; }
    void Read<T>(long position, out T value) where T : struct;
    int ReadArray<T>(long position, T[] array, int offset, int count) where T : struct;
}

internal sealed class MappedIrsdkMemory(MemoryMappedViewAccessor accessor) : IIrsdkMemory
{
    public long Capacity => accessor.Capacity;
    public void Read<T>(long position, out T value) where T : struct => accessor.Read(position, out value);
    public int ReadArray<T>(long position, T[] array, int offset, int count) where T : struct =>
        accessor.ReadArray(position, array, offset, count);
    public void Dispose() => accessor.Dispose();
}
