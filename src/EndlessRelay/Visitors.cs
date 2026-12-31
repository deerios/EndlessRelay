namespace EndlessRelay;

/// <summary>Counts who is connected, so that nobody can take all the room.</summary>
public sealed class Visitors(int most, int mostEach)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _connected = [];
    private int _all;

    /// <returns>False when there is no room. Otherwise <see cref="Leave"/> has to follow.</returns>
    public bool TryEnter(string address)
    {
        lock (_lock)
        {
            var own = _connected.GetValueOrDefault(address);
            if (_all >= most || own >= mostEach)
                return false;

            _connected[address] = own + 1;
            _all++;
            return true;
        }
    }

    public void Leave(string address)
    {
        lock (_lock)
        {
            _all--;
            if (--_connected[address] == 0)
                _connected.Remove(address);
        }
    }
}
