using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    internal static class Util
    {
        public static int FloorDiv(int a, int b) => (a >= 0 || a % b == 0) ? a / b : a / b - 1;

        public static void Notify(IServerPlayer? p, string msg)
        {
            p?.SendMessage(GlobalConstants.GeneralChatGroup, msg, EnumChatType.Notification);
        }
    }
}
