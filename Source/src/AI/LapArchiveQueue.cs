using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CircuitSuperExpand.AI
{
    // Main-thread ownership of the queue; workers receive detached lap data only.
    // Bound outstanding work and surface IO failures on the owning thread.
    internal sealed class LapArchiveQueue : IDisposable
    {
        private readonly List<Task> pending=new List<Task>();
        private bool disposed;
        internal void Enqueue(Action save)
        {
            if(disposed)throw new ObjectDisposedException(nameof(LapArchiveQueue));
            ObserveCompleted();
            if(pending.Count>=4)throw new InvalidOperationException("Human diagnostic archive backlog exceeded four laps.");
            // Each lap must see the previous lap's committed best time and index.
            var previous = pending.Count == 0 ? Task.CompletedTask : pending[pending.Count - 1];
            pending.Add(previous.ContinueWith(done => {
                done.GetAwaiter().GetResult();
                save();
            }, TaskScheduler.Default));
        }
        internal void ObserveCompleted()
        {
            for(int i=pending.Count-1;i>=0;i--)
                if(pending[i].IsCompleted){var task=pending[i];pending.RemoveAt(i);task.GetAwaiter().GetResult();}
        }
        internal void Flush()
        {
            try{Task.WaitAll(pending.ToArray());}finally{pending.Clear();}
        }
        public void Dispose()
        {
            if(disposed)return;
            disposed=true;
            Flush();
        }
    }
}
