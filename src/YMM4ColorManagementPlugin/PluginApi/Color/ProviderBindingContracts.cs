using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>寿命を独立して保持する参照です。要求を受け付けるときに登録が現行か確認し、失効した借用も
    /// 最後の返却までは資源を保持します。Retain を呼び出しても元の参照の所有権は移りません。</summary>
    internal interface IProviderBindingLease : IDisposable
    {
        IParticipant Provider
        {
            get;
        }
        IColorManagementHost Host
        {
            get;
        }
        BindingStamp Stamp
        {
            get;
        }
        ExecutionDomain Domain
        {
            get;
        }
        bool IsCurrent
        {
            get;
        }
        IProviderBindingLease Retain();
    }
    internal interface ITransformProviderBindingLease : IProviderBindingLease
    {
        ITransformProvider TransformProvider
        {
            get;
        }
        TransformProviderDescriptor TransformDescriptor
        {
            get;
        }
        new ITransformProviderBindingLease Retain();
    }
}
