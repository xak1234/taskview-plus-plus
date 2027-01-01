using Microsoft.UI.Xaml.Media;

namespace StayView;

// A DispatcherTimer-shaped clock that ticks once per rendered frame (CompositionTarget.Rendering),
// i.e. in step with the display refresh. A 16 ms DispatcherTimer rides the ~15.6 ms system
// timer and lands frames unevenly (16/31/16 ms), which is visible as judder in animations
// that Windows' own Task View does not have. Only subscribed while running, so an idle
// overview does not force continuous frames.
sealed class FrameTimer
{
    public event EventHandler<object>? Tick;
    public bool IsEnabled { get; private set; }
    public void Start()
    {
        if (IsEnabled) return;
        IsEnabled = true;
        CompositionTarget.Rendering += OnRendering;
    }
    public void Stop()
    {
        if (!IsEnabled) return;
        IsEnabled = false; generation++;
        CompositionTarget.Rendering -= OnRendering;
    }
    // Cross-process desktop queries can pump Windows messages. Running them inside
    // Rendering re-enters XAML during its protected draw and terminates the UI.
    readonly Microsoft.UI.Dispatching.DispatcherQueue dispatcher =
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    int generation;
    bool queued;
    void OnRendering(object? sender,object e)
    {
        if(queued || !IsEnabled)return;
        queued=true;
        int version=generation;
        if(!dispatcher.TryEnqueue(()=>{
            try { if(IsEnabled && version==generation)Tick?.Invoke(this,EventArgs.Empty); }
            finally { queued=false; }
        }))queued=false;
    }
}
