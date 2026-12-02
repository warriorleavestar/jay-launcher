using Android.App;
using Android.Content;
using Android.OS;

namespace Amber.Android;

[Service(Exported = false, Process = ":game")]
public class GameSessionService : Service
{
    public override IBinder OnBind(Intent? intent) => new Binder();
}

[Service(Exported = false, Process = ":sdlgame")]
public sealed class SdlGameSessionService : GameSessionService
{
}
