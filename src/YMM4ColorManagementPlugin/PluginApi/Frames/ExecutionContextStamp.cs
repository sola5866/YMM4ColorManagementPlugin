namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>Rendering が発行する識別情報です。Rendering が有効なネイティブ資源と照合します。</summary>
    internal readonly record struct ExecutionContextStamp
    {
        public ExecutionContextStamp(long contextId, long deviceId, long queueId, long deviceGeneration)
        {
            if (contextId <= 0 || deviceId <= 0 || queueId <= 0 || deviceGeneration <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(contextId));
            }

            ContextId = contextId;
            DeviceId = deviceId;
            QueueId = queueId;
            DeviceGeneration = deviceGeneration;
        }
        public long ContextId
        {
            get;
        }
        public long DeviceId
        {
            get;
        }
        public long QueueId
        {
            get;
        }
        public long DeviceGeneration
        {
            get;
        }
        public bool IsValid => ContextId > 0;
    }
}
