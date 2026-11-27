namespace GammaApp.Core;

public sealed class ShortcutBindings(Func<int, Hotkey, bool> register, Action<int> unregister) : IDisposable
{
    private readonly Dictionary<Guid, (int Id, Hotkey Shortcut)> bindings = [];
    private int nextId;

    public bool Bind(Guid action, Hotkey? shortcut)
    {
        bindings.TryGetValue(action, out var previous);
        if (shortcut == previous.Shortcut) return true;
        if (shortcut is null)
        {
            bindings.Remove(action);
        }
        else
        {
            if (!shortcut.IsValid || bindings.Values.Any(binding => binding.Shortcut == shortcut)) return false;
            int id;
            do { id = nextId = nextId % 0xBFFF + 1; }
            while (bindings.Values.Any(binding => binding.Id == id));
            if (!register(id, shortcut)) return false;
            bindings[action] = (id, shortcut);
        }
        if (previous.Id != 0) unregister(previous.Id);
        return true;
    }

    public Guid? FindAction(int id)
    {
        foreach (var (action, binding) in bindings)
            if (binding.Id == id) return action;
        return null;
    }

    public void Dispose()
    {
        foreach (var binding in bindings.Values) unregister(binding.Id);
        bindings.Clear();
    }
}
