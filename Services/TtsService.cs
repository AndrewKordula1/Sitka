using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;

namespace Sitka.Services;

/// <summary>
/// Thin, defensive wrapper over the system text-to-speech engine.
/// All failures are swallowed or rethrown only from SpeakAsync (the caller
/// reports them); TTS must never crash the app.
/// </summary>
public sealed class TtsService : IDisposable
{
    private readonly MediaPlayer _player = new();
    private bool _disposed;
    private bool _isPaused;

    /// <summary>
    /// Id of the voice to speak with (VoiceInformation.Id). Empty means
    /// the system default voice.
    /// </summary>
    public string VoiceId { get; set; } = "";

    /// <summary>
    /// All TTS voices installed on this PC. Empty if the speech runtime
    /// is unavailable; TTS must never crash the app.
    /// </summary>
    public static IReadOnlyList<VoiceInformation> GetInstalledVoices()
    {
        try { return SpeechSynthesizer.AllVoices; }
        catch { return Array.Empty<VoiceInformation>(); }
    }

    public bool IsSpeaking =>
        !_disposed && _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

    /// <summary>
    /// True while speech is paused mid-stream, so Play can resume it
    /// instead of starting the chapter over. The player state alone
    /// cannot say this: a paused player reports
    /// <see cref="IsSpeaking"/> == false, exactly like an idle one, so
    /// the paused state is tracked here (set by <see cref="Pause"/>,
    /// cleared by <see cref="Resume"/>, <see cref="Stop"/> and
    /// <see cref="SpeakAsync"/>).
    /// </summary>
    public bool IsPaused =>
        !_disposed && _isPaused &&
        _player.PlaybackSession.PlaybackState == MediaPlaybackState.Paused;

    /// <summary>Speak the given text aloud, replacing anything currently playing.</summary>
    public async Task SpeakAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            using var synth = new SpeechSynthesizer();
            // Use the chosen voice when it is still installed; otherwise
            // the synthesizer keeps its default.
            if (!string.IsNullOrEmpty(VoiceId))
            {
                var voice = GetInstalledVoices().FirstOrDefault(v =>
                    string.Equals(v.Id, VoiceId, StringComparison.OrdinalIgnoreCase));
                if (voice != null)
                    synth.Voice = voice;
            }
            var stream = await synth.SynthesizeTextToStreamAsync(text);
            if (_disposed)
                return;
            _player.Source = MediaSource.CreateFromStream(stream, stream.ContentType);
            _player.Play();
            _isPaused = false;
        }
        catch
        {
            // Reaching here means the engine or the audio device failed;
            // the caller turns it into a status message.
            throw;
        }
    }

    public void Pause()
    {
        try { _player.Pause(); _isPaused = true; } catch { /* TTS must never crash the app. */ }
    }

    public void Resume()
    {
        try { _player.Play(); _isPaused = false; } catch { /* TTS must never crash the app. */ }
    }

    public void Stop()
    {
        try
        {
            _player.Pause();
            _player.Source = null;
            _isPaused = false;
        }
        catch { /* TTS must never crash the app. */ }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _player.Dispose(); } catch { /* Best effort. */ }
    }
}
