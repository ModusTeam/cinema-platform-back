namespace Cinema.Catalog.Domain.Constants;

public static class S2ReferenceCatalog
{
    public static readonly IReadOnlyList<string> BaselineGenres =
    [
        "Бойовик", "Пригоди", "Анімація", "Комедія", "Кримінал",
        "Документальний", "Драма", "Сімейний", "Фентезі", "Історичний",
        "Жахи", "Музичний", "Детектив", "Мелодрама", "Наукова фантастика",
        "Телевізійний фільм", "Трилер", "Військовий", "Вестерн"
    ];

    public static readonly IReadOnlyList<(string Code, string Name)> BaselineLanguages =
    [
        ("uk", "Українська"),
        ("en", "Англійська"),
        ("fr", "Французька"),
        ("de", "Німецька"),
        ("es", "Іспанська"),
        ("it", "Італійська"),
        ("pl", "Польська"),
        ("ja", "Японська"),
        ("ko", "Корейська"),
        ("zh", "Китайська"),
        ("hi", "Гінді"),
        ("pt", "Португальська")
    ];

    public static readonly IReadOnlyList<(string Code, string Name)> BaselineCountries =
    [
        ("UA", "Україна"),
        ("US", "США"),
        ("GB", "Велика Британія"),
        ("FR", "Франція"),
        ("DE", "Німеччина"),
        ("CA", "Канада"),
        ("JP", "Японія"),
        ("KR", "Південна Корея"),
        ("IT", "Італія"),
        ("ES", "Іспанія"),
        ("AU", "Австралія"),
        ("NZ", "Нова Зеландія"),
        ("PL", "Польща"),
        ("IN", "Індія"),
        ("CN", "Китай"),
        ("SE", "Швеція"),
        ("DK", "Данія"),
        ("BE", "Бельгія"),
        ("IE", "Ірландія"),
        ("NL", "Нідерланди")
    ];

    public static readonly IReadOnlyList<(string Name, string Type)> BaselineTechnologies =
    [
        ("2D", "VIDEO_FORMAT"),
        ("3D", "VIDEO_FORMAT"),
        ("4K", "PROJECTION"),
        ("Laser", "PROJECTION"),
        ("Dolby Atmos", "AUDIO"),
        ("Dolby Digital 7.1", "AUDIO"),
        ("Dolby Digital 5.1", "AUDIO")
    ];

    public static readonly IReadOnlyList<string> BaselineSeatTypes =
    [
        "Standard",
        "Premium",
        "VIP"
    ];
}
