#pragma warning disable CS8600, CS8603, CS8618, CS8625
using System;
using System.Collections.Generic;
using KspMissionControl.Contracts;

namespace KspMissionControl.Bridge.Core
{
    public sealed class MainThreadUpdateBuffer
    {
        private readonly object _gate = new object();
        private readonly Queue<ChatterPollResponse> _pendingPolls = new Queue<ChatterPollResponse>();
        private HealthStatus _pendingHealth;

        public void PostChatterPoll(ChatterPollResponse poll)
        {
            if (poll == null)
            {
                return;
            }

            lock (_gate)
            {
                _pendingPolls.Enqueue(poll);
            }
        }

        public void PostHealthStatus(HealthStatus status)
        {
            if (status == null)
            {
                return;
            }

            lock (_gate)
            {
                _pendingHealth = status;
            }
        }

        public int DrainAndApply(
            SubtitleQueueManager queue,
            double unscaledTimeSec,
            Action<HealthStatus> onHealthApplied,
            Action<CommNetState> onCommNetApplied)
        {
            List<ChatterPollResponse> polls = null;
            HealthStatus health = null;

            lock (_gate)
            {
                if (_pendingPolls.Count > 0)
                {
                    polls = new List<ChatterPollResponse>(_pendingPolls.Count);
                    while (_pendingPolls.Count > 0)
                    {
                        polls.Add(_pendingPolls.Dequeue());
                    }
                }

                if (_pendingHealth != null)
                {
                    health = _pendingHealth;
                    _pendingHealth = null;
                }
            }

            int pollCount = 0;
            if (polls != null)
            {
                CommNetState latestCommNet = CommNetState.Green;
                bool hasCommNet = false;

                for (int i = 0; i < polls.Count; i++)
                {
                    ChatterPollResponse poll = polls[i];
                    if (poll == null)
                    {
                        continue;
                    }

                    pollCount++;
                    if (queue != null && poll.Items != null && poll.Items.Count > 0)
                    {
                        queue.Enqueue(poll.Items);
                    }

                    latestCommNet = poll.CurrentCommNetState;
                    hasCommNet = true;
                }

                if (hasCommNet && onCommNetApplied != null)
                {
                    onCommNetApplied(latestCommNet);
                }
            }

            if (queue != null)
            {
                queue.Tick(unscaledTimeSec);
            }

            if (health != null && onHealthApplied != null)
            {
                onHealthApplied(health);
            }

            return pollCount;
        }
    }
}
