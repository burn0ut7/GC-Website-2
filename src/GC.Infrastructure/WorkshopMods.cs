namespace GC.Infrastructure;

public record WorkshopMod(string Key, string Repository, string Id)
{
    public string Branch => Key=="Lobby" ? "main" : "dev";
    public static readonly WorkshopMod[] All = [
        new("Core","Global-Conflicts-ArmA/gc-reforger-core","623555110E2B2CA1"),
        new("Lobby","burn0ut7/gc-lobby","6A115D5DFF7ED870"),
        new("Units","Global-Conflicts-ArmA/gc-reforger-units","6156F2F771D5D73E"),
        new("Missions","Global-Conflicts-ArmA/gc-reforger-missions","62D55563549DA97C"),
        new("Workshop","burn0ut7/gc-reforger-workshop","6B8E05204D634FA9")
    ];
}
