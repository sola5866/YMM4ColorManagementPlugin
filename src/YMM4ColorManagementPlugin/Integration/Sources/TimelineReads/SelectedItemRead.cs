namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    internal sealed class SelectedItemRead
    {
        internal bool Held;
        internal bool Closed;
        internal bool Updating;
        internal bool Requesting;
        internal bool Managed;

        internal void BeginRequest()
        {
            lock (this)
            {
                if (Closed || Held || Updating || Requesting)
                {
                    throw new InvalidOperationException("The selected item already has an update or GPU read.");
                }

                Requesting = true;
            }
        }

        internal void EndRequest()
        {
            lock (this)
            {
                Requesting = false;
            }
        }

        internal void EndUpdate()
        {
            lock (this)
            {
                Updating = false;
            }
        }
    }
}
