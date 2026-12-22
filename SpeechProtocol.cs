using System.Collections.Generic;

// A channel belongs to exactly one utterance. No provider sees an HWND, a
// screenshot, or a desktop control in its audio session. It can only classify.
internal interface ISpeechProtocol
{
    string Start(string instructions);
    string[] Audio(byte[] pcm16);
    string[] Seal();
    SpeechSignal Read(Dictionary<string, object> frame, bool committed);
}

internal sealed class SpeechSignal
{
    internal string Reply;      // A required protocol response, never an input action.
    internal bool Ready;        // Server confirmed configuration.
    internal string Preview;    // Speculative transcript, only for local preselection.
    internal string Result;     // One complete {words,op,text,app} envelope after commit.
    internal bool Withdrawn;    // A cancelled response cannot trigger local replay.
}
