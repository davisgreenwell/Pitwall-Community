namespace Pitwall.Sdk;

/// <summary>The telemetry reader operations used by background capture.</summary>
public interface IIrsdkClient : IDisposable
{
    bool IsConnected { get; }
    int TickCount => -1;
    string SessionInfoYaml { get; }
    bool TryConnect();
    bool IsSimActive();
    void Disconnect();
    bool WaitForData(int timeoutMs = 32);
    bool TryGetVar(string name, out IrsdkClient.VarEntry entry);
    float GetFloat(string name);
    double GetDouble(string name);
    int GetInt(string name);
    bool GetBool(string name);
}
