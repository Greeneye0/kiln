// Made by tools/docs-site/snippets.py from docs/kiln/services/pets.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_pets_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 269 "docs/kiln/services/pets.md"
Events.On<PetOrderStateChangedEvent>(e =>
{
    if (e.Change.After.OrderState == PetOrderState.CarriedOut) Log.Info($"{e.Change.After.DisplayName} does what it was told");
});
#line default
        }
    }
}
