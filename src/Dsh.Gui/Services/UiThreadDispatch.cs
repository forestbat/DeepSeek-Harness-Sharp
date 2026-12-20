using Avalonia;
using Avalonia.Threading;

namespace Dsh.Gui.Services;

/** Dispatches actions to the Avalonia UI thread when running under a live application dispatcher. */
public static class UiThreadDispatch
{
    public static void Post(Action action)
    {
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(action);
        else
            action();
    }
}
