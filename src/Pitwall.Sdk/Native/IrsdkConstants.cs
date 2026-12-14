using System.Runtime.InteropServices;

namespace Pitwall.Sdk.Native;

/// <summary>
/// Constants for the iRacing shared memory interface.
/// These values are part of the iRacing public telemetry protocol.
/// Constants and packed .NET structs describe the telemetry protocol's memory layout.
/// </summary>
internal static class IrsdkConstants
{
    public const string MemMapFileName = "Local\\IRSDKMemMapFileName";
    public const string DataValidEventName = "Local\\IRSDKDataValidEvent";
    public const string BroadcastMessageName = "IRSDK_BROADCASTMSG";

    public const int MaxBufs = 4;
    public const int MaxString = 32;
    public const int MaxDesc = 64;
}

public enum IrsdkVarType : int
{
    Char = 0,
    Bool = 1,
    Int = 2,
    BitField = 3,
    Float = 4,
    Double = 5
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct IrsdkHeader
{
    public int Version;
    public int Status;
    public int TickRate;

    public int SessionInfoUpdate;
    public int SessionInfoLen;
    public int SessionInfoOffset;

    public int NumVars;
    public int VarHeaderOffset;

    public int NumBuf;
    public int BufLen;

    public int Pad1_0;
    public int Pad1_1;

    public IrsdkVarBuf VarBuf0;
    public IrsdkVarBuf VarBuf1;
    public IrsdkVarBuf VarBuf2;
    public IrsdkVarBuf VarBuf3;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct IrsdkVarBuf
{
    public int TickCount;
    public int BufOffset;
    public int Pad0;
    public int Pad1;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal unsafe struct IrsdkVarHeader
{
    public IrsdkVarType Type;
    public int Offset;
    public int Count;
    public byte CountAsTime;
    public byte Pad0;
    public byte Pad1;
    public byte Pad2;

    public fixed byte Name[IrsdkConstants.MaxString];
    public fixed byte Desc[IrsdkConstants.MaxDesc];
    public fixed byte Unit[IrsdkConstants.MaxString];
}
