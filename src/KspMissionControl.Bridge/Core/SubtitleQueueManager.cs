#pragma warning disable CS8603, CS8618, CS8625
using System;
using System.Collections.Generic;
using KspMissionControl.Contracts;

namespace KspMissionControl.Bridge.Core
{
    public sealed class SubtitleQueueManager
    {
        public const int DefaultMaxHistory = 100;
        public const double DefaultDisplayDurationSec = 4.6;
        public const double MinDisplayDurationSec = 4.0;
        public const double MaxDisplayDurationSec = 6.5;
        public const double FadeInSec = 0.35;
        public const double FadeOutSec = 0.65;

        private readonly object _gate = new object();
        private readonly Queue<SubtitleItem> _pending = new Queue<SubtitleItem>();
        private readonly List<SubtitleItem> _history = new List<SubtitleItem>();
        private readonly int _maxHistory;

        private SubtitleItem _activeItem;
        private double _activeStartTime;
        private double _activeDuration;
        private long _lastPollId;

        public SubtitleQueueManager(int maxHistory = DefaultMaxHistory)
        {
            _maxHistory = maxHistory > 0 ? maxHistory : DefaultMaxHistory;
        }

        public long LastPollId
        {
            get
            {
                lock (_gate)
                {
                    return _lastPollId;
                }
            }
        }

        public void Enqueue(IEnumerable<SubtitleItem> items)
        {
            if (items == null)
            {
                return;
            }

            lock (_gate)
            {
                foreach (SubtitleItem item in items)
                {
                    if (item == null)
                    {
                        continue;
                    }

                    if (item.Id <= _lastPollId)
                    {
                        continue;
                    }

                    _lastPollId = item.Id;
                    _pending.Enqueue(item);
                    _history.Add(item);

                    while (_history.Count > _maxHistory)
                    {
                        _history.RemoveAt(0);
                    }
                }
            }
        }

        public void Tick(double unscaledTimeSec)
        {
            lock (_gate)
            {
                if (_activeItem != null)
                {
                    double elapsed = unscaledTimeSec - _activeStartTime;
                    if (elapsed >= _activeDuration)
                    {
                        _activeItem = null;
                    }
                }

                if (_activeItem == null && _pending.Count > 0)
                {
                    _activeItem = _pending.Dequeue();
                    _activeStartTime = unscaledTimeSec;
                    double requested = _activeItem.DurationSec > 0.1
                        ? _activeItem.DurationSec
                        : DefaultDisplayDurationSec;
                    if (requested < MinDisplayDurationSec) requested = MinDisplayDurationSec;
                    if (requested > MaxDisplayDurationSec) requested = MaxDisplayDurationSec;
                    _activeDuration = requested;
                }
            }
        }

        public SubtitleItem GetActiveItem(double unscaledTimeSec, out float normalizedAlpha)
        {
            lock (_gate)
            {
                if (_activeItem == null)
                {
                    normalizedAlpha = 0.0f;
                    return null;
                }

                double elapsed = unscaledTimeSec - _activeStartTime;
                if (elapsed < 0.0) elapsed = 0.0;
                if (elapsed >= _activeDuration)
                {
                    normalizedAlpha = 0.0f;
                    return null;
                }

                float alpha = 1.0f;
                if (elapsed < FadeInSec)
                {
                    alpha = (float)(elapsed / FadeInSec);
                }
                else if (_activeDuration - elapsed < FadeOutSec)
                {
                    alpha = (float)((_activeDuration - elapsed) / FadeOutSec);
                }

                if (alpha < 0.0f) alpha = 0.0f;
                if (alpha > 1.0f) alpha = 1.0f;
                normalizedAlpha = alpha;
                return _activeItem;
            }
        }

        public List<SubtitleItem> GetHistorySnapshot()
        {
            lock (_gate)
            {
                return new List<SubtitleItem>(_history);
            }
        }

        public static string ResolveDisplayText(SubtitleItem item, DisplayLanguage preferredLanguage)
        {
            if (item == null)
            {
                return string.Empty;
            }

            if (preferredLanguage == DisplayLanguage.De)
            {
                if (!string.IsNullOrEmpty(item.TextDe)) return item.TextDe;
                if (!string.IsNullOrEmpty(item.TextDisplay)) return item.TextDisplay;
                return item.TextEn ?? string.Empty;
            }

            if (!string.IsNullOrEmpty(item.TextEn)) return item.TextEn;
            if (!string.IsNullOrEmpty(item.TextDisplay)) return item.TextDisplay;
            return item.TextDe ?? string.Empty;
        }

        public void Clear()
        {
            lock (_gate)
            {
                _pending.Clear();
                _history.Clear();
                _activeItem = null;
                _lastPollId = 0;
            }
        }
    }
}
