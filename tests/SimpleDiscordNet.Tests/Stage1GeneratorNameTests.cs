using SimpleDiscordNet.Commands;
using Xunit;

// A namespace that starts with letters of "global": the generator used to trim them off with TrimStart, so the
// generated code named "bbyGames.ButtonHandlers" and this project didn't compile
namespace lobbyGames
{
    public static class ButtonHandlers
    {
        public static int Clicks;

        [ComponentHandler("stage1-lobby-button")]
        public static Task ClickAsync(InteractionContext ctx)
        {
            Interlocked.Increment(ref Clicks);
            return Task.CompletedTask;
        }
    }
}

namespace SimpleDiscordNet.Tests
{
    [Collection(nameof(StaticEventsCollection))]
    public class Stage1GeneratorNameTests
    {
        [Fact]
        public void A_handler_in_a_namespace_starting_with_letters_of_global_keeps_its_full_name()
        {
            IGeneratedManifest manifest = GeneratedRegistry.Providers
                .Select(p => p.CreateManifest())
                .Single(m => m.Components.Any(c => c.Id == "stage1-lobby-button"));

            // Exactly one provider has it (Single above), and it lists it once; the real check is that this project compiled
            Assert.Single(manifest.Components, c => c.Id == "stage1-lobby-button");
        }
    }
}
