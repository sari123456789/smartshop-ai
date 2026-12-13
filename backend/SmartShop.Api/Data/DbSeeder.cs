using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Models;

namespace SmartShop.Api.Data;

public static class DbSeeder
{
    private static readonly (string NameHe, string Slug, string Hex)[] ColorData =
    [
        ("לבן", "white", "#FFFFFF"),
        ("שחור", "black", "#171717"),
        ("כחול", "blue", "#2457A6"),
        ("ירוק", "green", "#247A54"),
        ("אדום", "red", "#B83232"),
        ("חול", "sand", "#C8A878")
    ];

    private static readonly (string Value, string System, string Type)[] SizeData =
    [
        ("37", "EU", "footwear"), ("38", "EU", "footwear"), ("39", "EU", "footwear"), ("40", "EU", "footwear"), ("41", "EU", "footwear"), ("42", "EU", "footwear"),
        ("S", "INT", "clothing"), ("M", "INT", "clothing"), ("L", "INT", "clothing"), ("XL", "INT", "clothing"),
        ("One Size", "INT", "bag")
    ];

    private static readonly ProductSeed[] ProductData =
    [
        new("Classic Comfort", "shoes", "women", "נעלי הליכה רכות ונוחות עם סוליה גמישה, מתאימות ליום ארוך בעיר.", ["נעלי הליכה", "נוחות", "יומיומי", "עור"], 249),
        new("Northline Runner", "shoes", "unisex", "נעלי ריצה קלות עם תמיכה יציבה ואוורור לאימון וליום יום.", ["ריצה", "ספורט", "קל משקל", "נושם"], 329),
        new("Velora Street", "shoes", "women", "נעלי סניקרס עירוניות בגזרה נקייה ובצבעים שקל לשלב.", ["סניקרס", "עירוני", "יומיומי", "אופנתי"], 289),
        new("Morrow Loafer", "shoes", "men", "מוקסינים רכים בגימור מוקפד לעבודה וליציאה.", ["מוקסינים", "עבודה", "אלגנטי", "עור"], 399),
        new("Pebble Sandal", "shoes", "women", "סנדלים שטוחים עם רצועות מתכווננות להליכה נוחה בקיץ.", ["סנדלים", "קיץ", "שטוח", "נוחות"], 189),
        new("Atlas Trail", "shoes", "unisex", "נעלי שטח עם אחיזה מחוזקת והגנה לטיולים בשבילי טבע.", ["טיולים", "שטח", "אחיזה", "עמיד"], 459),
        new("Cedar High Top", "shoes", "men", "נעלי בד גבוהות בסגנון קלאסי עם ריפוד סביב הקרסול.", ["נעלי בד", "גבוהות", "קז'ואל", "רחוב"], 219),
        new("Luma Ballet", "shoes", "women", "נעלי בלרינה קלילות עם רצועה עדינה וסוליה גמישה.", ["בלרינה", "שטוח", "אלגנטי", "יומיומי"], 179),
        new("Ridge Chelsea", "shoes", "unisex", "מגפוני צ'לסי עם גומי צד וסוליה יציבה לעונת המעבר.", ["מגפונים", "צ'לסי", "סתיו", "עור"], 429),
        new("Harbor Court", "shoes", "men", "נעלי ספורט מינימליסטיות עם סוליה מרופדת לשימוש יומיומי.", ["ספורט", "מינימליסטי", "נוחות", "עירוני"], 269),
        new("Solstice Tee", "shirts", "unisex", "חולצת כותנה רכה בגזרה ישרה ובד נושם ללבישה יומיומית.", ["חולצת כותנה", "טי שירט", "נושם", "בסיס"], 99),
        new("Mica Linen Shirt", "shirts", "women", "חולצת פשתן קלילה עם שרוול ארוך ומראה טבעי.", ["פשתן", "חולצה מכופתרת", "קיץ", "קלילה"], 219),
        new("Foundry Oxford", "shirts", "men", "חולצת אוקספורד מכופתרת עם צווארון מובנה לעבודה ולפנאי.", ["אוקספורד", "מכופתרת", "עבודה", "כותנה"], 249),
        new("Cloudline Blouse", "shirts", "women", "חולצת ויסקוזה נשפכת עם קו צוואר עדין וגזרה נוחה.", ["חולצה", "ויסקוזה", "אלגנטי", "רכה"], 189),
        new("Tandem Polo", "shirts", "men", "חולצת פולו סרוגה עם צווארון קלאסי ובד עמיד.", ["פולו", "סריג", "קז'ואל", "כותנה"], 169),
        new("Juniper Knit", "shirts", "women", "סריג דק ונעים עם שרוול ארוך לשכבות בעונת המעבר.", ["סריג", "שכבות", "סתיו", "רך"], 279),
        new("Daybreak Henley", "shirts", "men", "חולצת הנלי רכה עם כפתורים קצרים וגזרה נינוחה.", ["הנלי", "יומיומי", "כותנה", "נינוח"], 149),
        new("Paperwing Tunic", "shirts", "women", "טוניקה ארוכה עם כיסים צדדיים וגזרה משוחררת.", ["טוניקה", "ארוכה", "כיסים", "נינוח"], 239),
        new("Drift Overshirt", "shirts", "unisex", "חולצת אוברשירט עבה שאפשר ללבוש כשכבה עליונה.", ["אוברשירט", "שכבות", "עבה", "כיסים"], 319),
        new("Fern Rib Top", "shirts", "women", "חולצת ריב צמודה מבד אלסטי ונעים לשילוב בשכבות.", ["ריב", "אלסטי", "צמוד", "שכבות"], 129),
        new("Aster Midi Skirt", "skirts", "women", "חצאית מידי בגזרה זורמת עם מותן נוחה וכיסים שימושיים.", ["חצאית מידי", "זורמת", "כיסים", "יומיומי"], 239),
        new("Willow Wrap Skirt", "skirts", "women", "חצאית מעטפת עם קשירה מתכווננת וגזרה מחמיאה.", ["מעטפת", "קשירה", "אלגנטי", "קיץ"], 219),
        new("Cinder Denim Skirt", "skirts", "women", "חצאית ג'ינס עם שסע קדמי ותפרים חזקים ללבישה יומיומית.", ["ג'ינס", "שסע", "יומיומי", "עמיד"], 269),
        new("Marlow Pleat Skirt", "skirts", "women", "חצאית קפלים קלילה עם תנועה רכה ומראה מסודר.", ["קפלים", "קלילה", "אלגנטי", "מידי"], 289),
        new("Tide Cotton Skirt", "skirts", "women", "חצאית כותנה קצרה עם גומי במותן להתאמה נוחה.", ["כותנה", "קצרה", "קיץ", "נוחות"], 159),
        new("Orchard A-Line", "skirts", "women", "חצאית A קלאסית עם גזרה נקייה שמתאימה למשרד ולפנאי.", ["A-line", "משרד", "קלאסי", "מידי"], 249),
        new("Sable Knit Skirt", "skirts", "women", "חצאית סריג רכה עם גמישות ותנועה נוחה לאורך היום.", ["סריג", "רכה", "אלסטי", "חורף"], 299),
        new("Lark Linen Skirt", "skirts", "women", "חצאית פשתן אוורירית בגזרה ישרה לימים חמים.", ["פשתן", "אוורירי", "קיץ", "ישרה"], 279),
        new("Meadow Tier Skirt", "skirts", "women", "חצאית שכבות קלילה עם מותן אלסטית וכיסים נסתרים.", ["שכבות", "אלסטי", "כיסים", "קלילה"], 229),
        new("Mistral Long Skirt", "skirts", "women", "חצאית ארוכה ונשפכת עם שסע צדדי לתנועה חופשית.", ["ארוכה", "נשפכת", "שסע", "ערב"], 319),
        new("Boreal Wool Coat", "coats", "women", "מעיל צמר מחמם עם כפתורים גדולים וכיסים עמוקים.", ["צמר", "חורף", "מחמם", "כיסים"], 899),
        new("Switchback Parka", "coats", "unisex", "פארקה עמידה לגשם עם כובע מתכוונן ובטנה קלה.", ["פארקה", "גשם", "עמיד", "טיולים"], 749),
        new("Slate Trench", "coats", "women", "מעיל טרנץ' קלאסי עם חגורה וגזרה אלגנטית לעונת המעבר.", ["טרנץ'", "חגורה", "מעבר", "אלגנטי"], 699),
        new("Copper Puffer", "coats", "men", "מעיל פוך קל ומבודד עם כיסים מוגנים ורוכסן מלא.", ["פוך", "מבודד", "חורף", "קל"], 799),
        new("Willow Rain Shell", "coats", "unisex", "מעיל גשם קל עם תפרים אטומים ואוורור לגב.", ["גשם", "אטום", "קל", "טיולים"], 529),
        new("Ember Wool Jacket", "coats", "men", "ז'קט צמר מחויט עם צווארון מובנה וסגירה נסתרת.", ["צמר", "מחויט", "עבודה", "מעבר"], 649),
        new("Cloudcrest Coat", "coats", "women", "מעיל ארוך ורך עם בטנה נעימה וכיסים רחבים.", ["ארוך", "רך", "בטנה", "חורף"], 859),
        new("Fieldnote Utility Coat", "coats", "unisex", "מעיל עבודה עם כיסים מרובים ובד כותנה עמיד.", ["עבודה", "כיסים", "כותנה", "עמיד"], 579),
        new("Nacre Crossbody", "bags", "women", "תיק צד קומפקטי עם רצועה מתכווננת ותא פנימי מרוכסן.", ["תיק צד", "קומפקטי", "רצועה", "יומיומי"], 189),
        new("Waypoint Tote", "bags", "unisex", "תיק קניות מרווח עם ידיות חזקות וכיס פנימי למפתחות.", ["תיק יד", "מרווח", "קניות", "כיסים"], 149)
    ];

    public static async Task SeedAsync(SmartShopDbContext db, CancellationToken cancellationToken = default)
    {
        foreach (var category in CategoryData)
        {
            if (!await db.Categories.AnyAsync(item => item.Slug == category.Slug, cancellationToken))
            {
                db.Categories.Add(new Category { NameHe = category.NameHe, Slug = category.Slug });
            }
        }

        foreach (var color in ColorData)
        {
            if (!await db.Colors.AnyAsync(item => item.Slug == color.Slug, cancellationToken))
            {
                db.Colors.Add(new Color { NameHe = color.NameHe, Slug = color.Slug, HexCode = color.Hex });
            }
        }

        foreach (var size in SizeData)
        {
            if (!await db.Sizes.AnyAsync(item => item.Value == size.Value && item.SizeSystem == size.System && item.SizeType == size.Type, cancellationToken))
            {
                db.Sizes.Add(new Size { Value = size.Value, SizeSystem = size.System, SizeType = size.Type });
            }
        }
        await db.SaveChangesAsync(cancellationToken);

        var categories = await db.Categories.ToDictionaryAsync(item => item.Slug, cancellationToken);
        var existingProducts = await db.Products.ToDictionaryAsync(item => item.Name, cancellationToken);
        foreach (var (seed, index) in ProductData.Select((item, index) => (item, index)))
        {
            if (existingProducts.ContainsKey(seed.Name))
            {
                continue;
            }

            var product = new Product
            {
                Name = seed.Name,
                Description = seed.Description,
                CategoryId = categories[seed.Category].Id,
                TargetAudience = seed.TargetAudience,
                Tags = seed.Tags,
                IsActive = index != ProductData.Length - 1
            };
            db.Products.Add(product);
            existingProducts.Add(seed.Name, product);
        }
        await db.SaveChangesAsync(cancellationToken);

        var colors = await db.Colors.ToDictionaryAsync(item => item.Slug, cancellationToken);
        var sizes = await db.Sizes.ToDictionaryAsync(item => (item.Value, item.SizeSystem, item.SizeType), cancellationToken);
        var existingSkus = (await db.ProductVariants.Select(item => item.SKU).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        foreach (var (seed, index) in ProductData.Select((item, index) => (item, index)))
        {
            var product = existingProducts[seed.Name];
            var variants = seed.Name == "Classic Comfort"
                ? new[]
                {
                    new VariantSeed("white", "38", "EU", "footwear", 249m, 5),
                    new VariantSeed("white", "39", "EU", "footwear", 249m, 0),
                    new VariantSeed("black", "38", "EU", "footwear", 259m, 3),
                    new VariantSeed("black", "39", "EU", "footwear", 259m, 7)
                }
                : CreateVariants(seed, index);

            for (var variantIndex = 0; variantIndex < variants.Length; variantIndex++)
            {
                var variantSeed = variants[variantIndex];
                var sku = $"SS-{index + 1:000}-{variantSeed.Color}-{variantSeed.Value.Replace(" ", "", StringComparison.Ordinal)}";
                if (!existingSkus.Add(sku))
                {
                    continue;
                }

                db.ProductVariants.Add(new ProductVariant
                {
                    Product = product,
                    ColorId = colors[variantSeed.Color].Id,
                    SizeId = sizes[(variantSeed.Value, variantSeed.System, variantSeed.Type)].Id,
                    SKU = sku,
                    Price = variantSeed.Price,
                    StockQuantity = variantSeed.Stock,
                    IsActive = !(index == 1 && variantIndex == 0)
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static VariantSeed[] CreateVariants(ProductSeed product, int index)
    {
        var colorSlugs = new[] { ColorData[index % ColorData.Length].Slug, ColorData[(index + 1) % ColorData.Length].Slug };
        var sizeData = product.Category switch
        {
            "shoes" => new[] { ("38", "EU", "footwear"), ("40", "EU", "footwear") },
            "bags" => new[] { ("One Size", "INT", "bag") },
            _ => new[] { ("M", "INT", "clothing"), ("L", "INT", "clothing") }
        };

        return colorSlugs.SelectMany((color, colorIndex) => sizeData.Select((size, sizeIndex) =>
            new VariantSeed(color, size.Item1, size.Item2, size.Item3,
                product.BasePrice + colorIndex * 10m,
                (index + colorIndex + sizeIndex) % 7 == 0 ? 0 : 2 + (index + sizeIndex) % 12))).ToArray();
    }

    private static readonly (string NameHe, string Slug)[] CategoryData =
    [
        ("נעליים", "shoes"), ("חולצות", "shirts"), ("חצאיות", "skirts"), ("מעילים", "coats"), ("תיקים", "bags")
    ];

    private sealed record ProductSeed(string Name, string Category, string TargetAudience, string Description, string[] Tags, decimal BasePrice);
    private sealed record VariantSeed(string Color, string Value, string System, string Type, decimal Price, int Stock);
}