using Cinema.Application.Common.Constants;

namespace Cinema.DbUpdater;

internal sealed record S6ServiceAccountSpec(
    string Key,
    string Email,
    string FirstName,
    string LastName,
    string Role,
    bool ScopedToCinema);

internal sealed record S6CustomerSeedSpec(
    int Index,
    string Key,
    string Email,
    string FirstName,
    string LastName,
    bool IsNamed,
    string TargetTier,
    int TargetBalance,
    string ScenarioSummary,
    int RegisteredDaysAgo,
    DateOnly? DateOfBirth,
    int? DobFirstSetDaysAgo,
    string? GoldState,
    string? BirthdayTodayState);

/// <summary>
/// S6 / S9 / S11 / S13 Synthetic Account Specification:
/// - 5 pure service accounts (Admin, Manager, Support, Controller1, Controller2) -> 0 Loyalty profiles
/// - 100 synthetic Ukrainian customers (20 named + 80 additional) -> exact registration age, DOB calendar, age group & tier distributions
/// </summary>
internal static class S6AccountSpec
{
    public static readonly IReadOnlyList<S6ServiceAccountSpec> ServiceAccounts =
    [
        new("svc-admin", "admin@demo.example", "Олександр", "Адмін", Roles.Admin, false),
        new("svc-manager", "manager@demo.example", "Ірина", "Менеджер", Roles.Manager, true),
        new("svc-support", "support@demo.example", "Максим", "Підтримка", Roles.Support, false),
        new("svc-controller1", "controller1@demo.example", "Тарас", "Контролер", Roles.Controller, true),
        new("svc-controller2", "controller2@demo.example", "Наталія", "Контролер", Roles.Controller, true)
    ];

    private static readonly string[] FirstNames =
    [
        "Андрій", "Олена", "Дмитро", "Марія", "Сергій", "Анна", "Володимир", "Тетяна",
        "Іван", "Юлія", "Олег", "Катерина", "Роман", "Софія", "Богдан", "Вікторія",
        "Павло", "Дарія", "Микола", "Христина", "Василь", "Оксана", "Євген", "Аліна",
        "Юрій", "Світлана", "Артем", "Людмила", "Назар", "Яна"
    ];

    private static readonly string[] LastNames =
    [
        "Коваленко", "Бондаренко", "Ткаченко", "Кравченко", "Олійник", "Шевчук", "Поліщук", "Бойко",
        "Ткачук", "Мельник", "Савченко", "Руденко", "Мороз", "Лисенко", "Петренко", "Клименко",
        "Павленко", "Кравчук", "Кузьменко", "Пономаренко", "Василенко", "Сидоренко", "Гончаренко", "Левченко",
        "Карпенко", "Демченко", "Гаврилюк", "Марченко", "Романюк", "Семенюк"
    ];

    public static IReadOnlyList<S6CustomerSeedSpec> BuildCustomers(DateTime referenceUtc)
    {
        var kyivTz = Cinema.Domain.Services.S5SchedulePolicy.ResolveTimeZone("Europe/Kyiv");
        var refLocalDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(referenceUtc, kyivTz));

        // Exact S6 registration age buckets across 100 customers:
        // 10 (1..7d), 15 (8..30d), 20 (31..90d), 20 (91..180d), 20 (181..365d), 15 (370..520d)
        var regAges = new int[100];
        // Named 20 (indices 0..19) get realistic registration ages consistent with their scenarios:
        int[] namedRegAges =
        [
            3,   // 0: new (0-7d)
            45,  // 1: bronze (31-90d)
            140, // 2: silver (91-180d)
            320, // 3: gold (181-365d)
            310, // 4: gold-used (181-365d)
            290, // 5: gold-reserved (181-365d)
            280, // 6: gold-pending (181-365d)
            270, // 7: gold-review (181-365d)
            120, // 8: near-silver (91-180d)
            240, // 9: near-gold (181-365d)
            160, // 10: birthday (91-180d, >= 30d eligible!)
            150, // 11: birthday-used (91-180d, >= 30d eligible!)
            400, // 12: expiring (>365d)
            420, // 13: expired (>365d)
            110, // 14: debt (91-180d)
            130, // 15: refund (91-180d)
            390, // 16: vip (>365d)
            200, // 17: bulk (181-365d)
            20,  // 18: booking (8-30d)
            380  // 19: mixed (>365d)
        ];
        Array.Copy(namedRegAges, regAges, 20);

        // Remaining quotas to hit exact 10 / 15 / 20 / 20 / 20 / 15:
        // Named used: [0-7]:1, [8-30]:1, [31-90]:1, [91-180]:6, [181-365]:7, [>365]:4
        // Remaining 80 need: [0-7]:9, [8-30]:14, [31-90]:19, [91-180]:14, [181-365]:13, [>365]:11 (sum = 80!)
        // Special assignments among indices 20..99:
        // 20 (spending-silver): 150d, 21 (spending-gold): 250d, 22 (gold-08): 300d, 23 (gold-09): 385d, 24 (gold-10): 395d,
        // 25 (bday-gold-reserved): 260d, 26 (bday-young-acct): 15d (<30d!), 27 (bday-late-dob): 120d, 28 (bday-no-prev): 100d, 29 (feb29): 450d
        var remPool = new List<int>();
        for (int i = 0; i < 9; i++) remPool.Add(2 + (i % 6));           // 0-7d
        for (int i = 0; i < 14; i++) remPool.Add(10 + (i % 19));       // 8-30d (includes 15d for young acct)
        for (int i = 0; i < 19; i++) remPool.Add(35 + (i * 2));        // 31-90d
        for (int i = 0; i < 14; i++) remPool.Add(95 + (i * 5));        // 91-180d
        for (int i = 0; i < 13; i++) remPool.Add(190 + (i * 12));      // 181-365d
        for (int i = 0; i < 11; i++) remPool.Add(375 + (i * 12));      // >365d

        // Place special customers into exact matching age slots so counts remain 10/15/20/20/20/15!
        int PopInRange(int min, int max)
        {
            int idx = remPool.FindIndex(v => v >= min && v <= max);
            int val = remPool[idx];
            remPool.RemoveAt(idx);
            return val;
        }

        regAges[20] = PopInRange(91, 180);   // spending-silver
        regAges[21] = PopInRange(181, 365);  // spending-gold
        regAges[22] = PopInRange(181, 365);  // gold-08
        regAges[23] = PopInRange(366, 600);  // gold-09
        regAges[24] = PopInRange(366, 600);  // gold-10
        regAges[25] = PopInRange(181, 365);  // bday-gold-reserved (GOLD, >=30d)
        regAges[26] = PopInRange(8, 25);     // bday-young-acct (<30d!)
        regAges[27] = PopInRange(91, 180);   // bday-late-dob (DOB set today)
        regAges[28] = PopInRange(91, 180);   // bday-no-prev (no prior qualifying purchase)
        regAges[29] = PopInRange(366, 600);  // feb29 anniversary
        for (int i = 30; i < 100; i++)
            regAges[i] = remPool[i - 30];

        // Exact S13 age groups among 80 customers with DOB: 24 (18-24), 30 (25-34), 16 (35-44), 7 (45-54), 3 (55-65)
        var targetAges = new List<int>(80);
        for (int i = 0; i < 24; i++) targetAges.Add(18 + (i % 7));
        for (int i = 0; i < 30; i++) targetAges.Add(25 + (i % 10));
        for (int i = 0; i < 16; i++) targetAges.Add(35 + (i % 10));
        for (int i = 0; i < 7; i++) targetAges.Add(45 + (i % 10));
        for (int i = 0; i < 3; i++) targetAges.Add(55 + (i * 3));

        // Exact S13 calendar groups among 100 customers:
        // 6 today (indices: 10 birthday, 11 birthday-used, 25 bday-gold-reserved, 26 bday-young-acct, 27 bday-late-dob, 28 bday-no-prev)
        // 2 tomorrow (indices: 30, 31)
        // 2 yesterday (indices: 32, 33)
        // 4 in 2..7 days (indices: 34, 35, 36, 37)
        // 20 null DOB (indices: 0 new, 18 booking, 82..99 -> 20 total!)
        // 66 other dates (including index 29 -> Feb 29 leap year!)
        var nullDobIndices = new HashSet<int> { 0, 18 };
        for (int i = 82; i < 100; i++) nullDobIndices.Add(i);

        DateOnly MakeDob(int ageYears, int month, int day)
        {
            int birthYear = refLocalDate.Year - ageYears;
            var candidate = new DateOnly(birthYear, month, Math.Min(day, DateTime.DaysInMonth(birthYear, month)));
            // Keep exact age bracket: if birthday hasn't happened yet this year, subtract 1 from birthYear.
            if (candidate.Month > refLocalDate.Month || (candidate.Month == refLocalDate.Month && candidate.Day > refLocalDate.Day))
                birthYear--;
            return new DateOnly(birthYear, month, Math.Min(day, DateTime.DaysInMonth(birthYear, month)));
        }

        int ageCursor = 0;
        var dobs = new DateOnly?[100];
        var dobSetDaysAgo = new int?[100];

        var todayIndices = new HashSet<int> { 10, 11, 22, 26, 27, 28 };
        for (int i = 0; i < 100; i++)
        {
            if (nullDobIndices.Contains(i))
            {
                dobs[i] = null;
                dobSetDaysAgo[i] = null;
                continue;
            }

            int age = targetAges[ageCursor++];
            DateOnly dob;
            if (todayIndices.Contains(i))
            {
                dob = MakeDob(age, refLocalDate.Month, refLocalDate.Day);
            }
            else if (i is 30 or 31)
            {
                var d = refLocalDate.AddDays(1);
                dob = MakeDob(age, d.Month, d.Day);
            }
            else if (i is 32 or 33)
            {
                var d = refLocalDate.AddDays(-1);
                dob = MakeDob(age, d.Month, d.Day);
            }
            else if (i is 34 or 35 or 36 or 37)
            {
                var d = refLocalDate.AddDays(2 + (i - 34));
                dob = MakeDob(age, d.Month, d.Day);
            }
            else if (i == 29)
            {
                // Guaranteed Feb 29 birth date (leap year, e.g. 1996-02-29 -> age ~30 in 2026)
                int leapYear = 1996;
                dob = new DateOnly(leapYear, 2, 29);
            }
            else
            {
                // Spread across months far from today (+20 .. +330 days)
                var d = refLocalDate.AddDays(20 + ((i * 17) % 300));
                if (d.Month == refLocalDate.Month && Math.Abs(d.Day - refLocalDate.Day) <= 7)
                    d = d.AddMonths(2);
                dob = MakeDob(age, d.Month, d.Day);
            }

            dobs[i] = dob;
            // S13 #11: index 27 has DOB set today -> ineligible! All others set at registration.
            dobSetDaysAgo[i] = i == 27 ? 0 : regAges[i];
        }

        // Exact 20 named accounts from S6 table (sum of target available balances = 4,215!)
        var namedDefs = new (string Key, string Email, string Tier, int Balance, string Summary, string? GoldState, string? BdayState)[]
        {
            ("new", "new@demo.example", "BRONZE", 0, "Без історії", "not_eligible", null),
            ("bronze", "bronze@demo.example", "BRONZE", 75, "Звичайний клієнт", "not_eligible", null),
            ("silver", "silver@demo.example", "SILVER", 250, "Активний клієнт", "not_eligible", null),
            ("gold", "gold@demo.example", "GOLD", 600, "Доступні переваги", "available", null),
            ("gold-used", "gold-used@demo.example", "GOLD", 180, "Місячну квоту використано", "used", null),
            ("gold-reserved", "gold-reserved@demo.example", "GOLD", 320, "Квоту зарезервовано", "reserved", null),
            ("gold-pending", "gold-pending@demo.example", "GOLD", 200, "Незавершена оплата (PAY-05)", "payment_pending", null),
            ("gold-review", "gold-review@demo.example", "GOLD", 150, "Звірка платежу (PAY-09)", "reconciliation_required", null),
            ("near-silver", "near-silver@demo.example", "BRONZE", 100, "Поблизу SILVER (11 візитів, 2 900 грн)", "not_eligible", null),
            ("near-gold", "near-gold@demo.example", "SILVER", 350, "Поблизу GOLD (23 візити, 6 500 грн)", "not_eligible", null),
            ("birthday", "birthday@demo.example", "SILVER", 120, "День народження (100/100 + подарунок)", "not_eligible", "available"),
            ("birthday-used", "birthday-used@demo.example", "BRONZE", 65, "Подарунок отримано, залишок 88/100", "not_eligible", "gift_granted"),
            ("expiring", "expiring@demo.example", "SILVER", 300, "Наближається прострочення (40/35/50/25/70/80)", "not_eligible", null),
            ("expired", "expired@demo.example", "BRONZE", 0, "Прострочені бали (250/100/150 -> 0)", "not_eligible", null),
            ("debt", "debt@demo.example", "BRONZE", 0, "Бонусний борг 50", "not_eligible", null),
            ("refund", "refund@demo.example", "SILVER", 175, "Повернення з відновленням джерел", "not_eligible", null),
            ("vip", "vip@demo.example", "GOLD", 450, "VIP_5 відкрито, квоту GOLD використано", "used", null),
            ("bulk", "bulk@demo.example", "SILVER", 230, "BULK_3 відкрито", "not_eligible", null),
            ("booking", "booking@demo.example", "BRONZE", 50, "Активна бронь (DEMO-07)", "not_eligible", null),
            ("mixed", "mixed@demo.example", "GOLD", 600, "GOLD, бали й гроші (контроль S4)", "available", null)
        };

        // Remaining 80 target tiers to hit exact S6 65 BRONZE / 25 SILVER / 10 GOLD:
        // Named counts: BRONZE=7 (new, bronze, near-silver, birthday-used, expired, debt, booking),
        //               SILVER=6 (silver, near-gold, birthday, expiring, refund, bulk),
        //               GOLD=7   (gold, gold-used, gold-reserved, gold-pending, gold-review, vip, mixed).
        // Remaining 80 MUST have: GOLD=3 (indices 22, 23, 24 = GOLD-08/09/10; wait: index 25 is bday-gold-reserved -> let's make 22, 23, 25 GOLD and 24 GOLD? Wait: 7 + 3 = 10 GOLD!
        // Let's map S11's 3 extra GOLD profiles cleanly:
        // - index 22 = GOLD-08 (available, also serves S13 today GOLD reserved? Wait: S11 says 4 available, 3 used, 1 reserved, 1 pending, 1 review = 10 GOLD!
        //   Named GOLD states: available=2 (gold, mixed), used=2 (gold-used, vip), reserved=1 (gold-reserved), pending=1 (gold-pending), review=1 (gold-review).
        //   So the 3 extra GOLD profiles MUST be: 2 available (GOLD-08, GOLD-09) + 1 used (GOLD-10)!
        //   And S13 today #3 ("додатковий GOLD з резервом подарунка і бюджету") uses GOLD-08 (index 22, GOLD available!) so total GOLD stays EXACTLY 10 and GOLD states stay EXACTLY 4/3/1/1/1!
        //   Let's double check S13 #11: "Для додаткового GOLD зарезервувати подарунок і відповідну частину бюджету за чинною спробою S8. Зберегти розподіл квот S11." YES!! Brilliant!!
        // Remaining 80 tiers: GOLD = 3 (indices 22, 23, 24), SILVER = 19 (indices 21, 27, 30..46), BRONZE = 58 (all others)!
        // Check: 7+58 = 65 BRONZE, 6+19 = 25 SILVER, 7+3 = 10 GOLD -> Total = 100!

        // Exact S9 balance distribution for the remaining 80:
        // 0: 12, 1-24: 15, 25-99: 27, 100-249: 13, 250-499: 7, 500-999: 4, 1000+: 2 (Total = 80!)
        // Must include all 12 boundary balances: 0, 1, 24, 25, 26, 49, 50, 74, 75, 100, 500, 1000!
        var remBalances = new List<int>(80);
        // 12 zeros
        for (int i = 0; i < 12; i++) remBalances.Add(0);
        // 15 in 1..24 (includes 1 and 24)
        remBalances.AddRange([1, 24, 2, 5, 8, 10, 12, 14, 15, 17, 18, 20, 21, 22, 23]);
        // 27 in 25..99 (includes 25, 26, 49, 50, 74, 75)
        remBalances.AddRange([25, 26, 49, 50, 74, 75, 28, 30, 32, 35, 38, 40, 42, 45, 52, 55, 58, 60, 63, 66, 70, 78, 80, 84, 88, 92, 96]);
        // 13 in 100..249 (includes 100)
        remBalances.AddRange([100, 110, 120, 130, 140, 150, 160, 170, 185, 195, 210, 225, 240]);
        // 7 in 250..499
        remBalances.AddRange([260, 285, 310, 340, 380, 420, 460]);
        // 4 in 500..999 (includes 500)
        remBalances.AddRange([500, 580, 690, 820]);
        // 2 in 1000+ (includes 1000)
        remBalances.AddRange([1000, 1150]);

        var result = new List<S6CustomerSeedSpec>(100);
        for (int i = 0; i < 20; i++)
        {
            var n = namedDefs[i];
            result.Add(new S6CustomerSeedSpec(
                i, $"cust-{n.Key}", n.Email,
                FirstNames[i % FirstNames.Length], LastNames[i % LastNames.Length],
                true, n.Tier, n.Balance, n.Summary,
                regAges[i], dobs[i], dobSetDaysAgo[i], n.GoldState, n.BdayState));
        }

        // Assign higher balances to GOLD/SILVER extra accounts cleanly while preserving exact multiset of 80 balances!
        // Put 1000, 1150, 820 on the 3 extra GOLD accounts (22, 23, 24), etc.
        var orderedRemBalances = new int[80];
        var pool = new List<int>(remBalances);
        int Take(int val) { pool.Remove(val); return val; }

        orderedRemBalances[0] = Take(150);   // idx 20: spending-silver (BRONZE)
        orderedRemBalances[1] = Take(340);   // idx 21: spending-gold (SILVER)
        orderedRemBalances[2] = Take(1000);  // idx 22: GOLD-08 (GOLD available + today birthday reserved!)
        orderedRemBalances[3] = Take(1150);  // idx 23: GOLD-09 (GOLD available, restored quota)
        orderedRemBalances[4] = Take(820);   // idx 24: GOLD-10 (GOLD used on Premium)
        orderedRemBalances[5] = Take(100);   // idx 25: regular
        orderedRemBalances[6] = Take(25);    // idx 26: bday-young-acct (BRONZE, <30d)
        orderedRemBalances[7] = Take(185);   // idx 27: bday-late-dob (SILVER, DOB set today)
        orderedRemBalances[8] = Take(0);     // idx 28: bday-no-prev (BRONZE, no prior purchase)
        orderedRemBalances[9] = Take(260);   // idx 29: feb29 (SILVER)
        for (int j = 10; j < 80; j++)
            orderedRemBalances[j] = pool[j - 10];

        var extraSilverIndices = new HashSet<int> { 21, 27, 29 };
        for (int idx = 30; extraSilverIndices.Count < 19; idx++)
            extraSilverIndices.Add(idx);

        for (int i = 20; i < 100; i++)
        {
            string key = i switch
            {
                20 => "cust-spending-silver",
                21 => "cust-spending-gold",
                22 => "cust-gold-08",
                23 => "cust-gold-09",
                24 => "cust-gold-10",
                26 => "cust-bday-young",
                27 => "cust-bday-late-dob",
                28 => "cust-bday-no-prev",
                29 => "cust-feb29",
                _ => $"cust-{i + 1:000}"
            };
            string email = $"{key}@demo.example";
            string tier = i is 22 or 23 or 24 ? "GOLD"
                : extraSilverIndices.Contains(i) ? "SILVER"
                : "BRONZE";
            string? goldState = i switch
            {
                22 => "available",
                23 => "available",
                24 => "used",
                _ => "not_eligible"
            };
            string? bdayState = i switch
            {
                22 => "reserved",
                26 => "account_too_young",
                27 => "dob_set_too_late",
                28 => "no_prior_purchase",
                _ => null
            };
            string summary = i switch
            {
                20 => "Spending Silver (BRONZE, 8 візитів, 3 500 грн)",
                21 => "Spending Gold (SILVER, 16 візитів, 7 100 грн)",
                22 => "GOLD-08 (available + сьогоднішній резерв ДН)",
                23 => "GOLD-09 (available, відновлена квота)",
                24 => "GOLD-10 (used на Premium)",
                26 => "Сьогодні ДН: вік акаунта < 30 днів",
                27 => "Сьогодні ДН: дату народження встановлено сьогодні",
                28 => "Сьогодні ДН: немає попередньої покупки",
                29 => "Дата народження 29 лютого (високосна річниця)",
                _ => $"Синтетичний клієнт #{i + 1:000}"
            };

            result.Add(new S6CustomerSeedSpec(
                i, key, email,
                FirstNames[i % FirstNames.Length], LastNames[(i + 7) % LastNames.Length],
                false, tier, orderedRemBalances[i - 20], summary,
                regAges[i], dobs[i], dobSetDaysAgo[i], goldState, bdayState));
        }

        return result;
    }
}
