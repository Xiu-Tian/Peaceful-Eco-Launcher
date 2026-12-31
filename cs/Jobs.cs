using System;
using System.Collections.Generic;
using System.Threading;

namespace Geode.Core
{
    /// <summary>用委托包装的简单后台任务。</summary>
    public class ActionJob : Job
    {
        private readonly Action<ActionJob> _body;


        public object Result;

        public ActionJob(string title, Action<ActionJob> body, bool cancellable) : base(title)
        {
            _body = body;
        }

        protected override void Execute()
        {
            if (_body != null) _body(this);
        }
    }

    /// <summary>带结果的后台任务。</summary>
    public class FuncJob<T> : Job
    {
        private readonly Func<Job, T> _body;
        public T Result;

        public FuncJob(string title, Func<Job, T> body) : base(title) { _body = body; }

        protected override void Execute()
        {
            Result = _body(this);
        }
    }
}
