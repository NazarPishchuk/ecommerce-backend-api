namespace ECommerce.Infrastructure.Persistence.Seeding;

public sealed record DemoCategory(
    string Name,
    DemoAccount Seller,
    IReadOnlyList<DemoProduct> Products);

public sealed record DemoProduct(
    string ImageUrl,
    string Name,
    decimal Price,
    int Quantity,
    string Description)
{
    /// <summary>
    /// Stored as Product.SeedKey. The original image path, because existing
    /// databases got their keys from the image column.
    /// </summary>
    public string SeedKey => ImageUrl;
}

/// <summary>
/// The demo catalog created by <see cref="DemoCatalogSeeder"/>.
/// Do not change the image paths: they are the seed keys of the products that existing
/// databases already contain, so a changed path would add a second product.
/// </summary>
public static class DemoCatalog
{
    // The sellers alternate, see DemoCatalogSeeder for the order of products.
    public static IReadOnlyList<DemoCategory> Categories { get; } =
    [
        new("Audio", DemoAccounts.TechSeller,
        [
            new("/images/products/wireless-over-ear-headphones.webp",
                "Wireless Over-Ear Headphones", 149.99m, 45,
                "Closed-back Bluetooth headphones with cushioned ear pads and an adjustable headband. The battery lasts up to 30 hours and charges over USB-C."),
            new("/images/products/compact-wireless-earbuds.webp",
                "Compact Wireless Earbuds", 79.99m, 80,
                "In-ear Bluetooth earbuds with a pocket-sized charging case. Touch controls handle calls and playback, and three sizes of silicone tips are included."),
            new("/images/products/portable-bluetooth-speaker.webp",
                "Portable Bluetooth Speaker", 59.99m, 60,
                "A small speaker with a fabric grille and a carrying loop. It resists splashes and plays for up to 12 hours on one charge."),
            new("/images/products/belt-drive-turntable.webp",
                "Belt-Drive Turntable", 249.99m, 3,
                "A two-speed turntable for 33 and 45 rpm records with an aluminium platter. The built-in preamp connects directly to powered speakers. A dust cover is included.")
        ]),
        new("Clothing", DemoAccounts.FashionSeller,
        [
            new("/images/products/organic-cotton-t-shirt.webp",
                "Organic Cotton T-Shirt", 19.99m, 120,
                "A plain crew-neck T-shirt in midweight organic cotton jersey. It has a regular fit and can be machine washed at 30 °C."),
            new("/images/products/slim-fit-denim-jeans.webp",
                "Slim-Fit Denim Jeans", 59.99m, 65,
                "Five-pocket jeans in dark blue denim with a little stretch. They sit at the waist and narrow slightly from the knee down."),
            new("/images/products/merino-wool-sweater.webp",
                "Merino Wool Sweater", 89.99m, 4,
                "A fine-knit crew-neck sweater made from merino wool. It is light enough to wear under a jacket and has ribbed cuffs and hem."),
            new("/images/products/waterproof-rain-jacket.webp",
                "Waterproof Rain Jacket", 119.99m, 28,
                "A hooded shell jacket with taped seams and a full-length zip. The adjustable cuffs and hem keep out wind, and both side pockets close with zips.")
        ]),
        new("Furniture", DemoAccounts.HomeSeller,
        [
            new("/images/products/three-seat-fabric-sofa.webp",
                "Three-Seat Fabric Sofa", 799.99m, 6,
                "A 210 cm wide sofa with a solid wood frame and woven polyester upholstery. The seat and back cushions have removable covers. The legs are attached at home."),
            new("/images/products/solid-oak-coffee-table.webp",
                "Solid Oak Coffee Table", 229.99m, 12,
                "A rectangular coffee table made from solid oak with an oiled finish. The top measures 110 by 60 cm, and the grain differs from table to table."),
            new("/images/products/velvet-accent-armchair.webp",
                "Velvet Accent Armchair", 289.99m, 5,
                "An upholstered armchair with a curved back and tapered metal legs. The velvet cover is polyester and can be cleaned with a damp cloth."),
            new("/images/products/five-tier-oak-bookshelf.webp",
                "Five-Tier Oak Bookshelf", 179.99m, 16,
                "An open bookshelf with five oak-veneer shelves on a black steel frame. It stands 180 cm tall and comes with a wall fixing.")
        ]),
        new("Computer Accessories", DemoAccounts.TechSeller,
        [
            new("/images/products/mechanical-keyboard.webp",
                "Mechanical Keyboard", 109.99m, 35,
                "A compact mechanical keyboard with tactile switches and white backlighting. It connects with a detachable USB-C cable and has two-step folding feet."),
            new("/images/products/wireless-ergonomic-mouse.webp",
                "Wireless Ergonomic Mouse", 44.99m, 70,
                "A vertical mouse that keeps the hand in a natural handshake position. It connects through a USB receiver and runs on one AA battery."),
            new("/images/products/aluminium-laptop-stand.webp",
                "Aluminium Laptop Stand", 34.99m, 55,
                "A fixed-height stand that raises a laptop screen closer to eye level. The open design lets air flow underneath, and rubber pads protect the laptop. It fits models from 11 to 16 inches."),
            new("/images/products/27-inch-4k-monitor.webp",
                "27-Inch 4K Monitor", 329.99m, 18,
                "A 27-inch IPS monitor with a resolution of 3840 by 2160 pixels. It has two HDMI ports and one DisplayPort, and the stand adjusts for height and tilt.")
        ]),
        new("Footwear", DemoAccounts.FashionSeller,
        [
            new("/images/products/white-leather-sneakers.webp",
                "White Leather Sneakers", 94.99m, 50,
                "Low-top sneakers with a smooth leather upper and a stitched rubber sole. The padded collar and removable insole suit all-day wear."),
            new("/images/products/suede-chelsea-boots.webp",
                "Suede Chelsea Boots", 139.99m, 22,
                "Ankle boots in tan suede with elastic side panels and a pull tab. The low heel and rubber outsole give a steady grip on pavement."),
            new("/images/products/lightweight-running-shoes.webp",
                "Lightweight Running Shoes", 84.99m, 48,
                "Road running shoes with a breathable mesh upper and a foam midsole. Reflective details on the heel improve visibility after dark."),
            new("/images/products/cork-footbed-sandals.webp",
                "Cork Footbed Sandals", 49.99m, 2,
                "Two-strap sandals with a contoured cork footbed lined in suede. The metal buckles adjust each strap separately.")
        ]),
        new("Home Decor", DemoAccounts.HomeSeller,
        [
            new("/images/products/ceramic-table-lamp.webp",
                "Ceramic Table Lamp", 54.99m, 32,
                "A table lamp with a glazed ceramic base and a linen shade. It is 45 cm tall and takes one E27 bulb, which is not included."),
            new("/images/products/round-wall-mirror.webp",
                "Round Wall Mirror", 74.99m, 24,
                "A round mirror, 70 cm across, in a slim black metal frame. It hangs from a single bracket, and the screws and wall plugs are included."),
            new("/images/products/handwoven-jute-rug.webp",
                "Handwoven Jute Rug", 99.99m, 0,
                "A flat rug woven by hand from natural jute, measuring 160 by 230 cm. Small variations in color and weave are part of the material."),
            new("/images/products/scented-soy-candle.webp",
                "Scented Soy Candle", 9.99m, 140,
                "A soy wax candle in a glass jar with a light scent of cedar and vanilla. It burns for around 35 hours.")
        ]),
        new("Smart Devices", DemoAccounts.TechSeller,
        [
            new("/images/products/smartwatch-with-silicone-band.webp",
                "Smartwatch with Silicone Band", 199.99m, 40,
                "A smartwatch with a round touchscreen, heart rate sensor and built-in GPS. It shows phone notifications and lasts up to five days between charges."),
            new("/images/products/smart-video-doorbell.webp",
                "Smart Video Doorbell", 129.99m, 0,
                "A battery-powered doorbell with a 1080p camera and two-way audio. It connects to home Wi-Fi and sends an alert to a phone when someone rings."),
            new("/images/products/smart-led-bulb.webp",
                "Smart LED Bulb", 12.99m, 150,
                "A dimmable E27 bulb with adjustable white and colored light. It connects over Wi-Fi without a separate hub and is controlled from a phone."),
            new("/images/products/robot-vacuum-cleaner.webp",
                "Robot Vacuum Cleaner", 399.99m, 14,
                "A robot vacuum for hard floors and low-pile carpet. It maps the rooms it cleans and returns to its charging dock when the battery runs low.")
        ]),
        new("Fashion Accessories", DemoAccounts.FashionSeller,
        [
            new("/images/products/canvas-backpack.webp",
                "Canvas Backpack", 64.99m, 38,
                "A 20-litre backpack in heavy cotton canvas with padded shoulder straps. Inside there is a sleeve for a 15-inch laptop and a small zipped pocket."),
            new("/images/products/brown-leather-belt.webp",
                "Brown Leather Belt", 29.99m, 75,
                "A 3.5 cm wide belt cut from full-grain leather. It has a brushed metal buckle and works with jeans or chinos."),
            new("/images/products/classic-aviator-sunglasses.webp",
                "Classic Aviator Sunglasses", 39.99m, 60,
                "Aviator sunglasses with a thin metal frame and adjustable nose pads. The tinted lenses give UV400 protection, and a soft pouch is included."),
            new("/images/products/ribbed-wool-beanie.webp",
                "Ribbed Wool Beanie", 14.99m, 90,
                "A rib-knit beanie in a soft wool blend with a fold-up cuff. It stretches to fit most adults and should be washed by hand.")
        ]),
        new("Kitchen", DemoAccounts.HomeSeller,
        [
            new("/images/products/cast-iron-skillet.webp",
                "Cast Iron Skillet", 42.99m, 36,
                "A pre-seasoned 26 cm skillet that works on every hob, including induction, and in the oven. Wash it by hand and dry it straight away to protect the surface."),
            new("/images/products/pour-over-coffee-maker.webp",
                "Pour-Over Coffee Maker", 36.99m, 42,
                "A glass carafe with a reusable stainless steel filter. It brews up to 800 ml of coffee, and the wooden collar keeps the neck cool enough to hold."),
            new("/images/products/ceramic-dinnerware-set.webp",
                "Ceramic Dinnerware Set", 69.99m, 26,
                "A 12-piece set with four dinner plates, four side plates and four bowls. The glazed ceramic is safe for the dishwasher and microwave."),
            new("/images/products/bamboo-cutting-board.webp",
                "Bamboo Cutting Board", 24.99m, 85,
                "A 38 by 28 cm bamboo board with a groove that catches juices. Both sides can be used, and the cut-out handle makes it easy to carry.")
        ])
    ];
}
