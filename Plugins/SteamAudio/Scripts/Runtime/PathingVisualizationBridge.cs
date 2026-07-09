//
// Bridge so game scripts can register a pathing visualization callback
// without creating an assembly reference from SteamAudioUnity to Assembly-CSharp.
//

namespace SteamAudio
{
    public static class PathingVisualizationBridge
    {
        static PathingVisualizationCallback sCallback;

        public static PathingVisualizationCallback Callback
        {
            get => sCallback;
            set => sCallback = value;
        }
    }
}
