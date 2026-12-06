namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>一回のエフェクト処理を、処理器・ファクトリー・セッションと関連する世代で識別します。既定値は無効です。</summary>
    internal readonly record struct EffectExecutionStamp
    {
        public EffectExecutionStamp(long effectId, long processorId, long factoryId, long sessionId,
            long hostGeneration, long operationGeneration, long inputGeneration,
            long presentationGeneration, long contextGeneration)
        {
            if (effectId <= 0 || processorId <= 0 || factoryId <= 0 || sessionId <= 0 ||
                hostGeneration <= 0 || operationGeneration <= 0 || inputGeneration <= 0 ||
                presentationGeneration <= 0 || contextGeneration <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(effectId));
            }

            EffectId = effectId;
            ProcessorId = processorId;
            FactoryId = factoryId;
            SessionId = sessionId;
            HostGeneration = hostGeneration;
            OperationGeneration = operationGeneration;
            InputGeneration = inputGeneration;
            PresentationGeneration = presentationGeneration;
            ContextGeneration = contextGeneration;
        }
        public long EffectId
        {
            get;
        }
        public long ProcessorId
        {
            get;
        }
        public long FactoryId
        {
            get;
        }
        public long SessionId
        {
            get;
        }
        public long HostGeneration
        {
            get;
        }
        public long OperationGeneration
        {
            get;
        }
        public long InputGeneration
        {
            get;
        }
        public long PresentationGeneration
        {
            get;
        }
        public long ContextGeneration
        {
            get;
        }
        public bool IsValid => EffectId > 0;
    }
}
