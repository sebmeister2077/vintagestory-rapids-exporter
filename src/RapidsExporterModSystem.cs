using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    public class RapidsExporterModSystem : ModSystem
    {
        private RapidsCommands? commands;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

        public override void StartServerSide(ICoreServerAPI api)
        {
            commands = new RapidsCommands(api, Mod.Logger);
            commands.Register();
        }

        public override void Dispose()
        {
            commands?.Dispose();
            Noise.LandformThreadSafetyPatch.Remove();
        }
    }
}
