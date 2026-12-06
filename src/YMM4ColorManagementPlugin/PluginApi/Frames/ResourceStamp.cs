namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>画像と配置グラフの識別情報は、同じグラフを指す場合も別に保持します。</summary>
    internal readonly record struct ResourceStamp
    {
        public ResourceStamp(long ownerId, long generation, long imageId, long layoutImageId)
        {
            if (ownerId <= 0 || generation <= 0 || imageId <= 0 || layoutImageId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(ownerId));
            }

            OwnerId = ownerId;
            Generation = generation;
            ImageId = imageId;
            LayoutImageId = layoutImageId;
        }
        public long OwnerId
        {
            get;
        }
        public long Generation
        {
            get;
        }
        public long ImageId
        {
            get;
        }
        public long LayoutImageId
        {
            get;
        }
        public bool IsValid => OwnerId > 0;
    }
}
