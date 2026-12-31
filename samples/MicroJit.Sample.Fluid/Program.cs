using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fluid;
using MicroJit.Expressions;
using MicroJit.Runtime;
using MicroJit.Sample.Fluid;

var parser = new FluidParser();

(string Name, string Template, string[] IntParams, int[] IntArgs, string[] StrParams, string[] StrArgs)[] cases =
[
    (
        "OrderCard",
        """<div class="order"><h2>Hello {{ name | upcase }}</h2>{% assign total = qty | times: price %}{% if total > 100 %}{% assign final = total | minus: 15 %}<span class="vip">VIP Total: ${{ final }}</span>{% else %}<span>Total: ${{ total }}</span>{% endif %}</div>""",
        ["qty", "price"],
        [5, 29],
        ["name"],
        ["Sebastien"]
    ),
    (
        "HtmlTable50",
        """<table>{% for i in (1..50) %}<tr><td>#{{ i }}</td><td>{{ i | times: price }}</td></tr>{% endfor %}</table>""",
        ["price"],
        [17],
        [],
        []
    ),
    (
        "StatusBanner",
        """{% if score >= 90 %}[GOLD]{% elsif score >= 70 %}[SILVER]{% else %}[BRONZE]{% endif %} User={{ user | downcase }} Points={{ score | plus: bonus }}""",
        ["score", "bonus"],
        [82, 18],
        ["user"],
        ["Alice_Smith"]
    ),
];

Console.WriteLine("=== Fluid + MicroJit Sample (100% NativeAOT-compatible Liquid Template JIT) ===");
Console.WriteLine($"{"Template",-16} | {"Out Chars",9} | {"Fluid Render",14} | {"MicroJit (Span)",16} | {"Speedup",9}");
Console.WriteLine(new string('-', 78));

Span<char> outBuf = stackalloc char[4096];

foreach (var (name, source, intParams, intArgs, strParams, strArgs) in cases)
{
    if (!parser.TryParse(source, out var fluidTemplate, out var error))
        throw new InvalidOperationException($"Fluid parse failed for {name}: {error}");

    using var mj = FluidMicroJitCompiler.Compile(fluidTemplate, intParams, strParams, JitBackendKind.NativeJit);

    var ctx = new TemplateContext();
    for (int i = 0; i < intParams.Length; i++) ctx.SetValue(intParams[i], intArgs[i]);
    for (int i = 0; i < strParams.Length; i++) ctx.SetValue(strParams[i], strArgs[i]);

    // Verify character-for-character parity!
    string fluidOut = fluidTemplate.Render(ctx);
    string mjOut = mj.Render(intArgs, strArgs);
    if (!string.Equals(fluidOut, mjOut, StringComparison.Ordinal))
        throw new InvalidOperationException($"Output mismatch on {name}!\nFluid:    '{fluidOut}'\nMicroJit: '{mjOut}'");

    // Warmup
    for (int i = 0; i < 100; i++)
    {
        _ = fluidTemplate.Render(ctx);
        _ = mj.RenderToSpan(outBuf, intArgs, strArgs);
    }

    const int iters = 20_000;
    var swFluid = Stopwatch.StartNew();
    int lenF = 0;
    for (int i = 0; i < iters; i++)
        lenF = fluidTemplate.Render(ctx).Length;
    swFluid.Stop();

    mj.SetStringArgs(strArgs);
    int a0 = intArgs.Length > 0 ? intArgs[0] : 0;
    int a1 = intArgs.Length > 1 ? intArgs[1] : 0;
    int a2 = intArgs.Length > 2 ? intArgs[2] : 0;
    int a3 = intArgs.Length > 3 ? intArgs[3] : 0;

    var swMj = Stopwatch.StartNew();
    int lenM = 0;
    using (var session = mj.CreateSession())
    {
        for (int i = 0; i < iters; i++)
            lenM = (int)session.InvokeWithBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(outBuf), a0, a1, a2, a3);
    }
    swMj.Stop();

    if (lenF != lenM) throw new InvalidOperationException($"Length mismatch: {lenF} vs {lenM}");

    double usFluid = swFluid.Elapsed.TotalMicroseconds / iters;
    double usMj = swMj.Elapsed.TotalMicroseconds / iters;
    Console.WriteLine($"{name,-16} | {lenM,9} | {usFluid,11:F2} us | {usMj,13:F2} us | {usFluid / usMj,8:F1}x");
}

// =============================================================================
// Phase 2: Direct .NET Class / Nested Object / String / T[] Array Templates
// Zero reflection (uses [UnsafeAccessor] + JitField.Class), zero CallHelper callbacks!
// =============================================================================

Console.WriteLine();
Console.WriteLine("=== Phase 2: Direct .NET Class/String/Array ObjPtr Templates (Zero Callbacks, Zero Reflection) ===");
Console.WriteLine($"{"Template",-18} | {"Out Chars",9} | {"Fluid Render",14} | {"MicroJit ObjPtr",16} | {"Speedup",9}");
Console.WriteLine(new string('-', 80));

var fluidOptions = new TemplateOptionsBuilder()
    .ConfigureMemberAccess(m =>
    {
        m.Register<OrderCardModel, string>("name", x => x.Name);
        m.Register<OrderCardModel, int>("qty", x => x.Qty);
        m.Register<OrderCardModel, int>("price", x => x.Price);

        m.Register<StatusBannerModel, string>("user", x => x.User);
        m.Register<StatusBannerModel, int>("score", x => x.Score);
        m.Register<StatusBannerModel, int>("bonus", x => x.Bonus);

        m.Register<InvoiceCustomer, string>("name", x => x.Name);

        m.Register<InvoiceLineItem, string>("sku", x => x.Sku);
        m.Register<InvoiceLineItem, int>("qty", x => x.Qty);
        m.Register<InvoiceLineItem, int>("price", x => x.Price);

        m.Register<InvoiceModel, InvoiceCustomer>("customer", x => x.Customer);
        m.Register<InvoiceModel, InvoiceLineItem[]>("items", x => x.Items);
        m.Register<InvoiceModel, int>("subtotal", x => x.Subtotal);
    })
    .Build();

// 1. OrderCard over direct C# class (zero string helper callbacks!)
{
    string source = cases[0].Template;
    if (!parser.TryParse(source, out var fluidTemplate, out var error))
        throw new InvalidOperationException($"Fluid parse failed: {error}");

    var schema = new FluidModelSchema()
        .AddString("name", JitField.Class((OrderCardModel m) => ref ModelAccessors.OrderCardName(m), "Name"))
        .AddInt32("qty", JitField.Class((OrderCardModel m) => ref ModelAccessors.OrderCardQty(m), "Qty"))
        .AddInt32("price", JitField.Class((OrderCardModel m) => ref ModelAccessors.OrderCardPrice(m), "Price"));

    var model = new OrderCardModel { Name = "Sebastien", Qty = 5, Price = 29 };
    BenchmarkDirectTemplate("OrderCard(Obj)", fluidTemplate, schema, model, fluidOptions, outBuf);
}

// 2. StatusBanner over direct C# class (zero string helper callbacks!)
{
    string source = cases[2].Template;
    if (!parser.TryParse(source, out var fluidTemplate, out var error))
        throw new InvalidOperationException($"Fluid parse failed: {error}");

    var schema = new FluidModelSchema()
        .AddString("user", JitField.Class((StatusBannerModel m) => ref ModelAccessors.BannerUser(m), "User"))
        .AddInt32("score", JitField.Class((StatusBannerModel m) => ref ModelAccessors.BannerScore(m), "Score"))
        .AddInt32("bonus", JitField.Class((StatusBannerModel m) => ref ModelAccessors.BannerBonus(m), "Bonus"));

    var model = new StatusBannerModel { User = "Alice_Smith", Score = 82, Bonus = 18 };
    BenchmarkDirectTemplate("StatusBanner(Obj)", fluidTemplate, schema, model, fluidOptions, outBuf);
}

// 3. InvoiceReport over nested C# object graph + InvoiceLineItem[] array loop!
{
    const string invoiceTemplate =
        """<div class="invoice"><h1>{{ customer.name | upcase }}</h1><ul>{% for item in items %}<li>{{ item.sku }}: {{ item.qty }} x ${{ item.price }} = ${{ item.qty | times: item.price }}</li>{% endfor %}</ul><p>Subtotal: ${{ subtotal }}</p></div>""";

    if (!parser.TryParse(invoiceTemplate, out var fluidTemplate, out var error))
        throw new InvalidOperationException($"Fluid parse failed for InvoiceReport: {error}");

    var customerSchema = new FluidModelSchema()
        .AddString("name", JitField.Class((InvoiceCustomer c) => ref ModelAccessors.CustomerName(c), "Name"));

    var itemSchema = new FluidModelSchema()
        .AddString("sku", JitField.Class((InvoiceLineItem i) => ref ModelAccessors.ItemSku(i), "Sku"))
        .AddInt32("qty", JitField.Class((InvoiceLineItem i) => ref ModelAccessors.ItemQty(i), "Qty"))
        .AddInt32("price", JitField.Class((InvoiceLineItem i) => ref ModelAccessors.ItemPrice(i), "Price"));

    var invoiceSchema = new FluidModelSchema()
        .AddObject("customer", JitField.Class((InvoiceModel m) => ref ModelAccessors.InvoiceCustomer(m), "Customer"), customerSchema)
        .AddArray<InvoiceLineItem>("items", JitField.Class((InvoiceModel m) => ref ModelAccessors.InvoiceItems(m), "Items"), itemSchema)
        .AddInt32("subtotal", JitField.Class((InvoiceModel m) => ref ModelAccessors.InvoiceSubtotal(m), "Subtotal"));

    var items = new InvoiceLineItem[12];
    int subtotal = 0;
    for (int i = 0; i < items.Length; i++)
    {
        int q = 1 + (i % 4);
        int p = 15 + i * 7;
        items[i] = new InvoiceLineItem { Sku = $"SKU-{1000 + i}", Qty = q, Price = p };
        subtotal += q * p;
    }

    var invoice = new InvoiceModel
    {
        Customer = new InvoiceCustomer { Name = "Sebastien Ros" },
        Items = items,
        Subtotal = subtotal,
    };

    BenchmarkDirectTemplate("Invoice12(Obj[])", fluidTemplate, invoiceSchema, invoice, fluidOptions, outBuf);
}

static void BenchmarkDirectTemplate<TModel>(
    string label,
    IFluidTemplate fluidTemplate,
    FluidModelSchema schema,
    TModel model,
    TemplateOptions fluidOptions,
    Span<char> outBuf)
    where TModel : class
{
    using var mj = FluidDirectObjectCompiler.Compile<TModel>(fluidTemplate, schema, JitBackendKind.NativeJit);
    var ctx = new TemplateContext(model, fluidOptions);

    string fluidOut = fluidTemplate.Render(ctx);
    string mjOut = mj.Render(model);
    if (!string.Equals(fluidOut, mjOut, StringComparison.Ordinal))
        throw new InvalidOperationException($"Direct-object output mismatch on {label}!\nFluid:    '{fluidOut}'\nMicroJit: '{mjOut}'");

    for (int i = 0; i < 100; i++)
    {
        _ = fluidTemplate.Render(ctx);
        _ = mj.RenderToSpan(outBuf, model);
    }

    const int iters = 20_000;
    var swFluid = Stopwatch.StartNew();
    int lenF = 0;
    for (int i = 0; i < iters; i++)
        lenF = fluidTemplate.Render(ctx).Length;
    swFluid.Stop();

    var swMj = Stopwatch.StartNew();
    int lenM = 0;
    using (var session = mj.CreateSession())
    {
        for (int i = 0; i < iters; i++)
            lenM = (int)session.InvokeWithCharsAndObject(outBuf, model);
    }
    swMj.Stop();

    if (lenF != lenM)
        throw new InvalidOperationException($"Length mismatch on {label}: {lenF} vs {lenM}");

    double usFluid = swFluid.Elapsed.TotalMicroseconds / iters;
    double usMj = swMj.Elapsed.TotalMicroseconds / iters;
    Console.WriteLine($"{label,-18} | {lenM,9} | {usFluid,11:F2} us | {usMj,13:F2} us | {usFluid / usMj,8:F1}x");
}

public sealed class OrderCardModel
{
    public string Name { get; set; } = string.Empty;
    public int Qty { get; set; }
    public int Price { get; set; }
}

public sealed class StatusBannerModel
{
    public string User { get; set; } = string.Empty;
    public int Score { get; set; }
    public int Bonus { get; set; }
}

public sealed class InvoiceCustomer
{
    public string Name { get; set; } = string.Empty;
}

public sealed class InvoiceLineItem
{
    public string Sku { get; set; } = string.Empty;
    public int Qty { get; set; }
    public int Price { get; set; }
}

public sealed class InvoiceModel
{
    public InvoiceCustomer Customer { get; set; } = new();
    public InvoiceLineItem[] Items { get; set; } = [];
    public int Subtotal { get; set; }
}

internal static class ModelAccessors
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Name>k__BackingField")]
    public static extern ref string OrderCardName(OrderCardModel m);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Qty>k__BackingField")]
    public static extern ref int OrderCardQty(OrderCardModel m);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Price>k__BackingField")]
    public static extern ref int OrderCardPrice(OrderCardModel m);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<User>k__BackingField")]
    public static extern ref string BannerUser(StatusBannerModel m);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Score>k__BackingField")]
    public static extern ref int BannerScore(StatusBannerModel m);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Bonus>k__BackingField")]
    public static extern ref int BannerBonus(StatusBannerModel m);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Name>k__BackingField")]
    public static extern ref string CustomerName(InvoiceCustomer c);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Sku>k__BackingField")]
    public static extern ref string ItemSku(InvoiceLineItem i);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Qty>k__BackingField")]
    public static extern ref int ItemQty(InvoiceLineItem i);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Price>k__BackingField")]
    public static extern ref int ItemPrice(InvoiceLineItem i);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Customer>k__BackingField")]
    public static extern ref InvoiceCustomer InvoiceCustomer(InvoiceModel m);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Items>k__BackingField")]
    public static extern ref InvoiceLineItem[] InvoiceItems(InvoiceModel m);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Subtotal>k__BackingField")]
    public static extern ref int InvoiceSubtotal(InvoiceModel m);
}
