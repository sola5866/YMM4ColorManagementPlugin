namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>ホストが一つのネイティブインスタンスに発行する識別情報です。ポインターやパスによる同一性は示しません。</summary>
    internal readonly record struct HostObjectId
    {
        public HostObjectId(long hostGeneration, long localId)
        {
            if (hostGeneration <= 0 || localId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(localId));
            }

            HostGeneration = hostGeneration;
            LocalId = localId;
        }
        public long HostGeneration
        {
            get;
        }
        public long LocalId
        {
            get;
        }
        public bool IsValid => HostGeneration > 0;
    }
}
