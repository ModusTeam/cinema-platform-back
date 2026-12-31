namespace Cinema.Domain.Constants;

public record S3HallSpec(
    string Name,
    int Rows,
    int SeatsPerRow,
    int[] BlockSizes,
    int StandardCount,
    int PremiumCount,
    int VipCount,
    IReadOnlyList<string> Technologies,
    IReadOnlyDictionary<int, string> RowCategories);

public static class S3ReferenceCatalog
{
    public const string DefaultCinemaName = "Київ-Центр";
    public const string DefaultCinemaCity = "Київ";
    public const string DefaultCinemaAddress = "вул. Хрещатик, 22";
    public const string DefaultCinemaTimeZone = "Europe/Kyiv";

    public static readonly IReadOnlyList<S3HallSpec> BaselineHalls =
    [
        new S3HallSpec(
            Name: "Grand",
            Rows: 10,
            SeatsPerRow: 18,
            BlockSizes: [5, 8, 5],
            StandardCount: 126,
            PremiumCount: 36,
            VipCount: 18,
            Technologies: ["2D", "3D", "4K", "Laser", "Dolby Atmos"],
            RowCategories: new Dictionary<int, string>
            {
                [1] = "Standard", [2] = "Standard", [3] = "Standard", [4] = "Standard", [5] = "Standard", [6] = "Standard",
                [7] = "Premium", [8] = "Premium",
                [9] = "VIP",
                [10] = "Standard"
            }),
        new S3HallSpec(
            Name: "Atmos",
            Rows: 10,
            SeatsPerRow: 15,
            BlockSizes: [5, 5, 5],
            StandardCount: 90,
            PremiumCount: 45,
            VipCount: 15,
            Technologies: ["2D", "3D", "4K", "Laser", "Dolby Atmos"],
            RowCategories: new Dictionary<int, string>
            {
                [1] = "Standard", [2] = "Standard", [3] = "Standard", [4] = "Standard", [5] = "Standard", [6] = "Standard",
                [7] = "Premium", [8] = "Premium", [9] = "Premium",
                [10] = "VIP"
            }),
        new S3HallSpec(
            Name: "Classic",
            Rows: 10,
            SeatsPerRow: 12,
            BlockSizes: [6, 6],
            StandardCount: 96,
            PremiumCount: 24,
            VipCount: 0,
            Technologies: ["2D", "Dolby Digital 7.1"],
            RowCategories: new Dictionary<int, string>
            {
                [1] = "Standard", [2] = "Standard", [3] = "Standard", [4] = "Standard", [5] = "Standard", [6] = "Standard",
                [7] = "Premium", [8] = "Premium",
                [9] = "Standard", [10] = "Standard"
            }),
        new S3HallSpec(
            Name: "Comfort",
            Rows: 10,
            SeatsPerRow: 10,
            BlockSizes: [5, 5],
            StandardCount: 60,
            PremiumCount: 20,
            VipCount: 20,
            Technologies: ["2D", "3D", "4K", "Laser", "Dolby Digital 7.1"],
            RowCategories: new Dictionary<int, string>
            {
                [1] = "Standard", [2] = "Standard", [3] = "Standard", [4] = "Standard", [5] = "Standard", [6] = "Standard",
                [7] = "Premium", [8] = "Premium",
                [9] = "VIP", [10] = "VIP"
            }),
        new S3HallSpec(
            Name: "Lounge",
            Rows: 5,
            SeatsPerRow: 10,
            BlockSizes: [5, 5],
            StandardCount: 10,
            PremiumCount: 20,
            VipCount: 20,
            Technologies: ["2D", "4K", "Laser", "Dolby Atmos"],
            RowCategories: new Dictionary<int, string>
            {
                [1] = "Standard",
                [2] = "Premium", [3] = "Premium",
                [4] = "VIP", [5] = "VIP"
            })
    ];
}
