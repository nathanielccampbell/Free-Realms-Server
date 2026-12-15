namespace Launcher.ViewModels;

/// <summary>
/// The game closed right after Play because it couldn't start its graphics, usually because another game or app holds
/// the graphics card (Helpers/ClientCrash.cs). Nate's wording, 2026-12-15.
/// </summary>
public partial class NotEnoughResources : Popup
{
    public override string Title => App.GetText("Text.Lodge.NoResources.Title");

    public string Body => App.GetText("Text.Lodge.NoResources.Body");
}
