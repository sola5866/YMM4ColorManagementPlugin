namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    // 待機中の資源一式をネイティブ描画先の寿命に合わせて保持する。
    // 進行中の Draw はホストが GPU の完了を確認するまで別に参照を保持する。
    internal sealed class ManagedPresentationSlot
    {
        private readonly record struct Target(object Devices, nint Context, int Width, int Height, long Generation, int Thread)
        {
            internal bool Matches(Target other) => ReferenceEquals(Devices, other.Devices)
                && Context != 0 && Context == other.Context && Width == other.Width && Height == other.Height
                && Generation == other.Generation && Thread == other.Thread;
        }

        private Target key;
        private IDisposable? idle;

        internal static ManagedPresentationCreate Create
        {
            get;
        } = () =>
        {
            var slot = new ManagedPresentationSlot();
            return (slot.Take, slot.Return, slot.Release);
        };

        private IDisposable? Take(object devices, nint context, int width, int height, long generation)
        {
            var available = idle;
            idle = null;
            if (available is null)
            {
                return null;
            }

            var previous = key;
            key = default;
            if (previous.Matches(new(devices, context, width, height, generation, Environment.CurrentManagedThreadId)))
            {
                return available;
            }

            available.Dispose();
            return null;
        }

        private void Return(object devices, nint context, int width, int height, long generation, IDisposable completed)
        {
            // 描画先のコールバックは、所有スレッド上でネイティブ描画と資源解放を順に処理する。
            if (idle is not null)
            {
                throw new InvalidOperationException("An idle presentation resource set already exists.");
            }

            key = new(devices, context, width, height, generation, Environment.CurrentManagedThreadId);
            idle = completed;
        }

        private void Release()
        {
            var old = idle;
            idle = null;
            key = default;
            old?.Dispose();
        }
    }

}
