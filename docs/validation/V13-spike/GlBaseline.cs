// SPDX-License-Identifier: GPL-3.0-or-later
// V13 spike: the ceiling of Avalonia's OpenGL control on this machine (clear only, render every frame).
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;

namespace V13Spike;

internal sealed class GlBaseline : OpenGlControlBase, IPlayerView
{
    private readonly Metrics _metrics;
    private int _n;
    public GlBaseline(Metrics metrics) => _metrics = metrics;
    public string Engine => "gl-baseline";
    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        float c = (_n++ % 60) / 60f;
        gl.ClearColor(c, 0.2f, 0.4f, 1);
        gl.Clear(0x4000);   // GL_COLOR_BUFFER_BIT
        _metrics.FramePresented();
        RequestNextFrameRendering();
    }
    public double Position => 0;
    public double Duration => 0;
    public void TogglePause() { }
    public void Seek(double seconds) { }
    public void SampleEngine() { }
    public void FinalStats() { }
}
