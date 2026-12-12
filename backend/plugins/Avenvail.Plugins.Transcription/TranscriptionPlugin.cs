namespace Avenvail.Plugins.Transcription;

public sealed class TranscriptionPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.transcription";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddConnectionType<AvenvailTranscriptionConnection, AvenvailTranscriptionConnectionType>();
        plugin.AddConnectionType<SpeechServerConnection, SpeechServerConnectionType>();
    }
}
