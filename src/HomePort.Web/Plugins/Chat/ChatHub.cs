using System.Threading.Channels;

namespace HomePort.Web.Plugins.Chat;

/// <summary>Something open chats are told: a new message, a deleted one, or that every message was deleted.</summary>
internal sealed record ChatEvent(string Type, object? Data);

/// <summary>
/// Hands chat events to every open chat (one server-sent event stream each). In memory only, so with several HomePort
/// instances each tells its own listeners; people on another instance see new messages when they reload. Bounded: at
/// most <see cref="MaxListeners"/> streams, <see cref="MaxPerUser"/> per person, and a reader more than
/// <see cref="Pending"/> events behind is cut off (its page reconnects and reloads) rather than holding memory.
/// </summary>
internal sealed class ChatHub
{
    public const int MaxListeners = 200;
    public const int MaxPerUser = 5;
    internal const int Pending = 64;

    private readonly List<Listener> _listeners = [];
    private readonly Lock _lock = new();

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _listeners.Count;
            }
        }
    }

    /// <summary>A new listener for <paramref name="userId"/>, or null when there are too many already. Dispose it when the stream ends.</summary>
    public Listener? Listen(int userId)
    {
        lock (_lock)
        {
            if (_listeners.Count >= MaxListeners || _listeners.Count(l => l.UserId == userId) >= MaxPerUser)
            {
                return null;
            }

            var listener = new Listener(this, userId);
            _listeners.Add(listener);
            return listener;
        }
    }

    public void Publish(ChatEvent chatEvent)
    {
        lock (_lock)
        {
            foreach (var listener in _listeners)
            {
                // Too far behind: dropping events (a delete, a clear) would leave the page wrong, so its stream ends
                // instead, and the page reconnects and reloads the history.
                if (!listener.Channel.Writer.TryWrite(chatEvent))
                {
                    listener.Lost = true;
                    listener.Channel.Writer.TryComplete();
                }
            }
        }
    }

    private void Remove(Listener listener)
    {
        lock (_lock)
        {
            _listeners.Remove(listener);
        }
    }

    internal sealed class Listener(ChatHub hub, int userId) : IDisposable
    {
        public int UserId { get; } = userId;

        internal Channel<ChatEvent> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<ChatEvent>(
            new BoundedChannelOptions(Pending) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

        public ChannelReader<ChatEvent> Reader => Channel.Reader;

        /// <summary>It fell more than <see cref="Pending"/> events behind; its stream must end.</summary>
        public bool Lost { get; set; }

        public void Dispose()
        {
            hub.Remove(this);
            Channel.Writer.TryComplete();
        }
    }
}
