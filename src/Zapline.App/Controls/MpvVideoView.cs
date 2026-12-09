using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Zapline.Player.Mpv;

namespace Zapline.App.Controls;

/// <summary>
/// Hosts mpv's OpenGL render output. Spec §5.1: exactly one instance, owned by the shell,
/// never removed from the visual tree or reparented (detaching frees the GL context).
/// <para>
/// This runs on the UI thread, which is Avalonia's render thread: only <see cref="MpvRenderContext"/>
/// (mpv_render_context_*) may be called here. Every other mpv call goes through IPlayer.
/// </para>
/// </summary>
public sealed class MpvVideoView : OpenGlControlBase
{
    public static readonly StyledProperty<MpvClient?> ClientProperty =
        AvaloniaProperty.Register<MpvVideoView, MpvClient?>(nameof(Client));

    /// <summary>Whether to flip vertically when rendering into Avalonia's FBO. Confirmed in Task 7 Step 6.</summary>
    private static readonly bool FlipY = true;

    /// <summary>When mpv last released a frame (its update callback, on mpv's thread): with video-sync=audio, the frame's pts on the audio clock.</summary>
    private static long _lastRelease;

    private MpvRenderContext? _render;
    private TopLevel? _topLevel;

    /// <summary>Set when creating the render context failed, so creation isn't retried every frame.</summary>
    private bool _failed;

    /// <summary>
    /// Raised on the UI thread each time a render context is created. When <see cref="RenderContextsCreated"/> is
    /// above 1 the previous one was lost, and mpv has disabled video for the current file: reload it.
    /// </summary>
    public event Action? RenderContextReady;

    /// <summary>Raised on the UI thread when the render context can't be created. Video stays off.</summary>
    public event Action<Exception>? RenderContextFailed;

    public static int RenderContextsCreated { get; private set; }

    public MpvClient? Client
    {
        get => GetValue(ClientProperty);
        set => SetValue(ClientProperty, value);
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_render is null)
        {
            if (_failed || Client is not { } client)
            {
                return;
            }

            try
            {
#if ZAPLINE_TEST_HOOKS
                if (TestHooks.FailRenderContext)
                {
                    throw new InvalidOperationException("Simulated render-context failure (ZAPLINE_TEST_FAIL_RENDER_CONTEXT)");
                }
#endif
                _render = new MpvRenderContext(
                    client,
                    gl.GetProcAddress,
                    () =>
                    {
                        Volatile.Write(ref _lastRelease, Stopwatch.GetTimestamp());
                        Dispatcher.UIThread.Post(RequestNextFrameRendering, DispatcherPriority.Render);
                    });
            }
            catch (Exception ex)
            {
                _failed = true;
                Trace.TraceError($"mpv render context creation failed: {ex}");
                RenderContextFailed?.Invoke(ex);
                return;
            }

            RenderContextsCreated++;
            RenderContextReady?.Invoke();
        }

        // Same truncation as OpenGlControlBase.GetPixelSize (Avalonia 12.2.1), so mpv fills exactly Avalonia's FBO.
        var scaling = _topLevel?.RenderScaling ?? TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var renderStart = Stopwatch.GetTimestamp();
        _render.Render(
            fb,
            Math.Max(1, (int)(Bounds.Width * scaling)),
            Math.Max(1, (int)(Bounds.Height * scaling)),
            FlipY);
        RenderCallStats.Record(renderStart); // stats overlay "Render call": a shader compile or a stall shows up here
        _render.ReportSwap(); // mpv_render_context_* only, on the render thread (M1 rule)

        // Inside Compositor.Commit, so this is the batch carrying this frame; Rendered completes on Avalonia's render thread
        // once it is drawn and handed to DWM. That is the cadence that reaches the screen (stats overlay "App render").
        // The release stamp rides along, so the cadence can tell the stream's own unevenness from what the app adds.
        var released = Volatile.Read(ref _lastRelease);
        ElementComposition.GetElementVisual(this)?.Compositor.RequestCompositionBatchCommitAsync().Rendered
            .ContinueWith(static (_, state) => RenderFrameStats.Frame((long)state!, Stopwatch.GetTimestamp()), released,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        _render?.Dispose();
        _render = null;
        _failed = false;
    }

    /// <summary>
    /// The GL context was lost (e.g. a GPU reset). Avalonia has already dropped it and re-initialises on the next
    /// frame, where a new render context is created. No context is current here, so mpv frees its GL objects blind.
    /// Freeing blind is required: mpv allows one render context per core, so leaking this one would block recreation.
    /// </summary>
    protected override void OnOpenGlLost()
    {
        _render?.Dispose();
        _render = null;
        _failed = false; // A new GL context may succeed where the old one failed.
        base.OnOpenGlLost();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged += OnScalingChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged -= OnScalingChanged;
            _topLevel = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientProperty)
        {
            RequestNextFrameRendering();
        }
    }

    // A DPI change keeps Bounds (in DIPs) the same, so OpenGlControlBase doesn't redraw on its own.
    private void OnScalingChanged(object? sender, EventArgs e) => RequestNextFrameRendering();
}
