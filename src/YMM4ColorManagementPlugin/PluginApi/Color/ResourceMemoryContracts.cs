using YMM4ColorManagementPlugin.PluginApi.FileSource;
namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    // 同梱コンポーネント内で確保量を管理するために使う。予約には要求したバイト数を記録する。
    // フレームやネイティブ資源へのアクセス権限、完了を確認する権限は別に扱う。
    internal interface IResourceMemoryAllocation : IDisposable
    {
        void Commit();
        void Isolate();
    }
    internal interface ICpuResourceMemoryBudget
    {
        long OptionalCacheBytes
        {
            get;
        }
        ICpuResourceMemoryAllocation Reserve(long bytes, string purpose, bool alreadyAllocated = false);
        byte[] AllocateBytes(int length, string purpose);
        void AdoptBytes(byte[] storage, string purpose);
    }
    internal interface ICpuResourceMemoryAllocation : IResourceMemoryAllocation
    {
        // 作業領域の容量予約は、計測した小さい容量の確定結果に引き継げる。
        // 予約の拡大や別の物理割り当ては、この操作では行わない。
        void ReduceTo(long bytes);
    }
    internal interface IGpuResourceMemoryBudget
    {
        ICpuResourceMemoryBudget Cpu
        {
            get;
        }
        long AdapterLuid
        {
            get;
        }
        bool SystemMemory
        {
            get;
        }
        bool SystemMemoryKnown => true;
        long OptionalCacheBytes
        {
            get;
        }
        IResourceMemoryAllocation Reserve(long localBytes, long nonLocalBytes, string purpose, bool alreadyAllocated = false);
    }
    internal interface IResourceMemoryHost
    {
        ICpuResourceMemoryBudget? CpuMemory
        {
            get;
        }
        IGpuResourceMemoryBudget? GetAdapterMemory(long adapterLuid);
        // 成功・重複・失敗のどの場合も、取得した観測結果の所有権はここに移る。
        // 受理するのは容量だけで、コンテキストやフレームの識別情報は発行しない。
        IGpuResourceMemoryBudget? AdmitAdapterMemory(IResourceMemoryObservation observation);
    }
    internal interface IResourceMemoryObservation : IDisposable
    {
        long AdapterLuid
        {
            get;
        }
        bool? SystemMemory => null;
        GpuMemoryAvailability Read();
    }
    internal readonly record struct CpuMemoryAvailability(long TotalPhysical, long AvailablePhysical, long TotalCommit, long AvailableCommit);
    internal readonly record struct GpuMemoryAvailability(long LocalBudget, long LocalUsage, long NonLocalBudget, long NonLocalUsage, bool SystemMemory, bool SystemMemoryKnown = true);
}
