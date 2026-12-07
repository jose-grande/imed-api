using IMed.Api.Application.Abstractions;
using IMed.Api.Application.Authorization;
using IMed.Api.Application.Locations;
using IMed.Api.Domain.Billing.Catalog;

namespace IMed.Api.Application.Billing;

public sealed record BillableItemDto(
    Guid Id,
    string Code,
    string Name,
    string Kind,
    string Component,
    Guid TaxCodeId,
    decimal DefaultPrice,
    string PaymentTiming,
    Guid? LabTestId,
    Guid? LabPanelId,
    string? ServiceCode,
    bool Active,
    bool PricePending = false,
    string? SpecialtyCode = null,
    string? ConsultationType = null,
    /// <summary>Artículo de inventario que lo originó (farmacia, insumos), si es uno.</summary>
    Guid? StockItemId = null);

/// <summary>Un cobrable con su precio ya resuelto y la razón. Es lo que consume la caja.</summary>
public sealed record PricedItemDto(
    BillableItemDto Item,
    decimal Price,
    string PriceSource,
    Guid? PriceListId,
    string? PriceListName,
    decimal? MinPrice,
    decimal? DiscountPctMax,
    string Explanation);

public static class BillableItemMapper
{
    public static BillableItemDto ToDto(BillableItem i) =>
        new(i.Id, i.Code, i.Name, i.Kind.ToString(), i.Component.ToString(), i.TaxCodeId,
            i.DefaultPrice, i.PaymentTiming.ToString(), i.LabTestId, i.LabPanelId,
            i.ServiceCode, i.Active, i.PricePending, i.SpecialtyCode, i.ConsultationType?.ToString(), i.StockItemId);
}

public sealed class SearchBillableItemsHandler(IBillingCatalogRepository repo)
{
    public async Task<IReadOnlyList<BillableItemDto>> HandleAsync(
        Guid orgId, string? term, bool activeOnly, int limit, CancellationToken ct = default)
    {
        // Hasta 1000: la pantalla del catálogo los trae todos para filtrar y contar por categoría
        // sin ir al servidor en cada tecla. Un catálogo de laboratorio real pasa de 200.
        var rows = await repo.SearchItemsAsync(orgId, term, activeOnly, Math.Clamp(limit, 1, 1000), ct);
        return rows.Select(BillableItemMapper.ToDto).ToList();
    }
}

public sealed record CreateBillableItemCommand(
    Guid OrganizationId,
    string Code,
    string Name,
    string Kind,
    Guid TaxCodeId,
    decimal DefaultPrice,
    string? PaymentTiming,
    string? Component,
    Guid? LabTestId,
    Guid? LabPanelId,
    string? ServiceCode);

public sealed class CreateBillableItemHandler(
    IBillingCatalogRepository repo, IFiscalRepository fiscal)
{
    public async Task<BillableItemDto> HandleAsync(
        CreateBillableItemCommand cmd, CancellationToken ct = default)
    {
        if (await repo.ItemCodeExistsAsync(cmd.OrganizationId, cmd.Code, ct))
        {
            throw new InvalidOperationException($"Ya existe un cobrable con el código '{cmd.Code}'.");
        }

        // El tributo tiene que existir en esta organización. Sin esta verificación, un id
        // equivocado produce un ítem que no sabe si paga ISV y el error aparece al facturar.
        _ = await fiscal.GetTaxCodeAsync(cmd.OrganizationId, cmd.TaxCodeId, ct)
            ?? throw new ArgumentException(
                "El tributo no existe en esta organización.", nameof(cmd));

        // Un examen tiene un solo cobrable (lo crea el sistema al darlo de alta, A6). Dar de alta
        // otro chocaría con el índice único y saldría como un error sin explicación.
        if (await repo.FindAnyByLabAsync(cmd.OrganizationId, cmd.LabTestId, cmd.LabPanelId, ct) is { } existente)
        {
            throw new InvalidOperationException(
                $"Ese examen ya tiene su cobrable ({existente.Code} — {existente.Name}). Editá su precio en vez de crear otro.");
        }

        var item = BillableItem.Create(
            cmd.OrganizationId, cmd.Code, cmd.Name,
            Parse<BillableItemKind>(cmd.Kind, BillableItemKind.Service),
            cmd.TaxCodeId, cmd.DefaultPrice,
            Parse(cmd.PaymentTiming, Domain.Billing.Catalog.PaymentTiming.Either),
            Parse(cmd.Component, BillableComponent.Global),
            cmd.LabTestId, cmd.LabPanelId, stockItemId: null, cmd.ServiceCode);

        await repo.AddItemAsync(item, ct);
        return BillableItemMapper.ToDto(item);
    }

    private static T Parse<T>(string? value, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? parsed : fallback;
}

/// <summary>
/// Resuelve el precio de un cobrable y devuelve <b>por qué</b> es ese.
///
/// <para>La explicación no es adorno: "¿por qué a este paciente se le cobró esto?" es la pregunta
/// más frecuente en una auditoría de facturación, y en los sistemas locales se responde llamando
/// a administración.</para>
/// </summary>
public sealed class ResolvePriceHandler(
    IBillingCatalogRepository repo, IClinicClock clock, ResolveActiveLocationHandler activeLocation)
{
    /// <param name="locationId">
    /// Sede del servicio cuando el origen la sabe (la cita). Si no, la sede activa de quien
    /// pregunta: es la misma que va a usar el cargo, así que lo cotizado es lo que se cobra.
    /// </param>
    public async Task<PricedItemDto?> HandleAsync(
        Guid orgId,
        Guid itemId,
        Guid? payerContractId = null,
        Guid? locationId = null,
        Guid? userId = null,
        CancellationToken ct = default)
    {
        var item = await repo.GetItemAsync(orgId, itemId, ct);
        if (item is null)
        {
            return null;
        }

        var sede = locationId ?? await activeLocation.HandleAsync(orgId, userId, null, ct);
        var resuelto = await repo.ResolvePriceAsync(item, clock.Today(), sede, payerContractId, ct);

        return new PricedItemDto(
            BillableItemMapper.ToDto(item),
            resuelto.Price,
            resuelto.Source.ToString(),
            resuelto.PriceListId,
            resuelto.PriceListName,
            resuelto.MinPrice,
            resuelto.DiscountPctMax,
            item.PricePending
                ? "Sin precio: el jefe administrativo tiene que fijarlo antes de facturar."
                : resuelto.Explain());
    }
}

/// <summary>Cobrables activos sin precio (D1): la lista que hay que completar antes de facturar.</summary>
public sealed class ListPricePendingItemsHandler(IBillingCatalogRepository repo)
{
    public async Task<IReadOnlyList<BillableItemDto>> HandleAsync(Guid orgId, CancellationToken ct = default) =>
        (await repo.ListPricePendingItemsAsync(orgId, ct)).Select(BillableItemMapper.ToDto).ToList();
}

public sealed record UpdateBillableItemCommand(
    Guid OrganizationId,
    Guid ItemId,
    string Name,
    Guid TaxCodeId,
    decimal DefaultPrice,
    string? PaymentTiming,
    bool? Active);

/// <summary>Resultado de editar un cobrable: el ítem y cuántos cargos que esperaban precio lo tomaron.</summary>
public sealed record UpdateBillableItemResult(BillableItemDto Item, int RepricedCharges);

/// <summary>
/// Edita un cobrable. Fijar el precio base es lo que resuelve un "sin precio" (D1).
///
/// <para><b>Los cargos que esperaban toman el precio en la misma operación.</b> Si no, el
/// paciente atendido ayer con un examen recién creado seguiría con una cuenta que no se puede
/// facturar aunque el precio ya exista. Se resuelve con la regla de siempre —tarifarios y luego
/// precio base— a la fecha de hoy, que es cuando el precio pasa a existir.</para>
/// </summary>
public sealed class UpdateBillableItemHandler(
    IBillingCatalogRepository repo,
    IBillingAccountRepository accounts,
    IFiscalRepository fiscal,
    IClinicClock clock)
{
    public async Task<UpdateBillableItemResult?> HandleAsync(
        UpdateBillableItemCommand cmd, CancellationToken ct = default)
    {
        var item = await repo.GetItemAsync(cmd.OrganizationId, cmd.ItemId, ct);
        if (item is null)
        {
            return null;
        }

        _ = await fiscal.GetTaxCodeAsync(cmd.OrganizationId, cmd.TaxCodeId, ct)
            ?? throw new ArgumentException("El tributo no existe en esta organización.", nameof(cmd));

        var estabaPendiente = item.PricePending;
        item.UpdateDetails(
            cmd.Name, cmd.TaxCodeId, cmd.DefaultPrice,
            Enum.TryParse<PaymentTiming>(cmd.PaymentTiming, ignoreCase: true, out var t) ? t : item.PaymentTiming);
        if (cmd.Active is false)
        {
            item.Deactivate();
        }
        else if (cmd.Active is true)
        {
            item.Reactivate();
        }

        // Los cargos se modifican antes de guardar el ítem: el repositorio de cuentas y el del
        // catálogo comparten la unidad de trabajo, así que el precio del ítem y el de sus cargos
        // pendientes se confirman en el mismo SaveChanges. Guardarlos por separado podría dejar
        // el ítem con precio y cargos que ya nadie va a volver a repreciar.
        var repreciados = 0;
        if (estabaPendiente)
        {
            var candidatos = await repo.GetPriceCandidatesAsync(cmd.OrganizationId, item.Id, ct);
            var pendientes = await accounts.ListPricePendingChargesForUpdateAsync(cmd.OrganizationId, item.Id, ct);
            // Cada cargo con el tarifario de la sede donde se prestó el servicio.
            foreach (var cargo in pendientes)
            {
                var precio = PriceResolver.Resolve(item, candidatos, clock.Today(), payerContractId: null, cargo.LocationId);
                cargo.ApplyPrice(precio.Price, precio.Source, precio.PriceListId);
            }
            repreciados = pendientes.Count;
        }
        await repo.UpdateItemAsync(item, ct);

        return new UpdateBillableItemResult(BillableItemMapper.ToDto(item), repreciados);
    }
}

// ── Tarifarios ────────────────────────────────────────────────────────────

public sealed record PriceListDto(
    Guid Id,
    string Code,
    string Name,
    string Kind,
    string Currency,
    int Priority,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    bool Active,
    bool InEffect,
    Guid? LocationId = null,
    string? LocationName = null,
    bool Editable = true);

public sealed record PriceListItemDto(
    Guid Id,
    Guid BillableItemId,
    string BillableItemCode,
    string BillableItemName,
    decimal Price,
    decimal? MinPrice,
    decimal? DiscountPctMax,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    bool InEffect);

public sealed class ListPriceListsHandler(
    IBillingCatalogRepository repo, ILocationRepository locations, IClinicClock clock)
{
    /// <param name="editScope">
    /// Dónde puede editar quien pregunta (<c>billing.pricing</c>). Todos ven todas las listas —para
    /// saber qué precio rige hace falta ver también las generales—, pero cada una dice si la puede
    /// tocar. Nulo = toda la organización.
    /// </param>
    public async Task<IReadOnlyList<PriceListDto>> HandleAsync(
        Guid orgId, LocationScope? editScope = null, CancellationToken ct = default)
    {
        var today = clock.Today();
        var rows = await repo.ListPriceListsAsync(orgId, ct);
        // Incluye las sedes desactivadas: una lista vieja sigue diciendo de qué sede era.
        var sedes = (await locations.ListAsync(orgId, activeOnly: false, ct)).ToDictionary(s => s.Id, s => s.Name);
        return rows.Select(l => PriceListMapper.ToDto(l, today, sedes, editScope)).ToList();
    }
}

internal static class PriceListMapper
{
    public static PriceListDto ToDto(
        PriceList l, DateOnly today, IReadOnlyDictionary<Guid, string> sedes, LocationScope? editScope = null) => new(
        l.Id, l.Code, l.Name, l.Kind.ToString(), l.Currency, l.Priority,
        l.ValidFrom, l.ValidTo, l.Active, l.IsInEffectOn(today),
        l.LocationId,
        l.LocationId is { } sede ? sedes.GetValueOrDefault(sede) : null,
        Editable: editScope?.Allows(l.LocationId) ?? true);

    /// <summary>
    /// Frena la escritura sobre una lista fuera del alcance del usuario. Una lista general cambia el
    /// precio en todas las sedes, así que solo la toca quien tiene alcance de organización.
    /// </summary>
    public static void EnsureEditable(PriceList lista, LocationScope? scope)
    {
        if (scope is null || scope.Allows(lista.LocationId))
        {
            return;
        }
        throw new OutOfLocationScopeException(lista.LocationId is null
            ? $"El tarifario '{lista.Name}' rige en todas las sedes: solo lo modifica un administrador o alguien con tarifarios de toda la organización."
            : $"El tarifario '{lista.Name}' es de otra sede: solo puede modificar los tarifarios de sus sedes.");
    }
}

public sealed record CreatePriceListCommand(
    Guid OrganizationId,
    string Code,
    string Name,
    string Kind,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    int Priority,
    string? Currency,
    Guid? LocationId = null,
    LocationScope? Scope = null);

public sealed class CreatePriceListHandler(
    IBillingCatalogRepository repo, ILocationRepository locations, IClinicClock clock)
{
    public async Task<PriceListDto> HandleAsync(CreatePriceListCommand cmd, CancellationToken ct = default)
    {
        var sedeLista = cmd.LocationId is { } pedida && pedida != Guid.Empty ? pedida : (Guid?)null;
        if (cmd.Scope is { } alcance && !alcance.Allows(sedeLista))
        {
            throw new OutOfLocationScopeException(sedeLista is null
                ? "Solo puede crear tarifarios de sus sedes: elija la sede. Las listas para todas las sedes las crea un administrador."
                : "Solo puede crear tarifarios de sus sedes.");
        }

        if (await repo.PriceListCodeExistsAsync(cmd.OrganizationId, cmd.Code, ct))
        {
            throw new InvalidOperationException($"Ya existe un tarifario con el código '{cmd.Code}'.");
        }

        var sedes = new Dictionary<Guid, string>();
        if (cmd.LocationId is { } sedeId && sedeId != Guid.Empty)
        {
            var sede = await locations.GetAsync(cmd.OrganizationId, sedeId, ct)
                ?? throw new ArgumentException("La sede indicada no existe en esta organización.", nameof(cmd));
            if (!sede.Active)
            {
                throw new ArgumentException("La sede indicada está desactivada.", nameof(cmd));
            }
            sedes[sede.Id] = sede.Name;
        }

        var lista = PriceList.Create(
            cmd.OrganizationId, cmd.Code, cmd.Name,
            Enum.TryParse<PriceListKind>(cmd.Kind, ignoreCase: true, out var k) ? k : PriceListKind.Public,
            cmd.ValidFrom, cmd.ValidTo, cmd.Priority, cmd.Currency ?? "HNL",
            locationId: cmd.LocationId);

        await repo.AddPriceListAsync(lista, ct);
        return PriceListMapper.ToDto(lista, clock.Today(), sedes, cmd.Scope);
    }
}

public sealed class ListPriceListItemsHandler(IBillingCatalogRepository repo, IClinicClock clock)
{
    public async Task<IReadOnlyList<PriceListItemDto>> HandleAsync(
        Guid orgId, Guid priceListId, CancellationToken ct = default)
    {
        var today = clock.Today();
        // Los anulados (reemplazados o quitados antes de empezar) no rigieron nunca: no se muestran.
        var precios = (await repo.ListPriceListItemsAsync(orgId, priceListId, ct)).Where(p => !p.IsVoided).ToList();

        // Los nombres se resuelven en un solo barrido: una consulta por línea convertiría abrir
        // un tarifario de 200 ítems en 200 viajes a la base.
        var items = (await repo.SearchItemsAsync(orgId, null, activeOnly: false, limit: 1000, ct))
            .ToDictionary(i => i.Id);

        return precios.Select(p =>
        {
            items.TryGetValue(p.BillableItemId, out var item);
            return new PriceListItemDto(
                p.Id, p.BillableItemId,
                item?.Code ?? "(?)", item?.Name ?? "(cobrable eliminado)",
                p.Price, p.MinPrice, p.DiscountPctMax,
                p.ValidFrom, p.ValidTo, p.IsInEffectOn(today));
        }).ToList();
    }
}

public sealed record SetPriceCommand(
    Guid OrganizationId,
    Guid PriceListId,
    Guid BillableItemId,
    decimal Price,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    decimal? MinPrice,
    decimal? DiscountPctMax,
    LocationScope? Scope = null);

/// <summary>
/// Fija el precio de un cobrable en un tarifario. <b>Reemplaza</b> al que hubiera.
///
/// <para>Antes agregaba siempre un precio más: fijar dos veces el mismo cobrable dejaba dos
/// precios vigentes en la misma lista y se cobraba cualquiera de los dos. Ahora el anterior deja
/// de regir el día antes de que empiece el nuevo (o se anula, si todavía no había empezado), en la
/// misma operación. No se borra: explica los cargos que se cobraron con él.</para>
///
/// <para>Sin fecha, rige desde hoy: es lo que quiere quien corrige un precio en pantalla.</para>
/// </summary>
public sealed class SetPriceHandler(IBillingCatalogRepository repo, IClinicClock clock)
{
    public async Task<PriceListItemDto> HandleAsync(SetPriceCommand cmd, CancellationToken ct = default)
    {
        var lista = await repo.GetPriceListAsync(cmd.OrganizationId, cmd.PriceListId, ct)
            ?? throw new ArgumentException("El tarifario no existe.", nameof(cmd));
        PriceListMapper.EnsureEditable(lista, cmd.Scope);

        var item = await repo.GetItemAsync(cmd.OrganizationId, cmd.BillableItemId, ct)
            ?? throw new ArgumentException("El cobrable no existe.", nameof(cmd));

        var today = clock.Today();
        var desde = cmd.ValidFrom ?? today;
        var existentes = await repo.ListPricesForItemForUpdateAsync(
            cmd.OrganizationId, cmd.PriceListId, cmd.BillableItemId, ct);

        // Uno por cobrable y fecha de inicio (índice único): si ya hay uno que empieza ese día, se
        // corrige ese. Si no, nace otro y los demás dejan de regir antes de que empiece.
        var mismoDia = existentes.FirstOrDefault(p => p.ValidFrom == desde);
        PriceListItem? nuevo = null;
        PriceListItem precio;
        if (mismoDia is not null)
        {
            mismoDia.Correct(cmd.Price, cmd.MinPrice, cmd.DiscountPctMax, cmd.ValidTo);
            precio = mismoDia;
        }
        else
        {
            precio = nuevo = PriceListItem.Create(
                cmd.OrganizationId, cmd.PriceListId, cmd.BillableItemId, cmd.Price,
                desde, cmd.ValidTo, cmd.MinPrice, cmd.DiscountPctMax);
        }
        foreach (var anterior in existentes.Where(p => p != mismoDia))
        {
            anterior.EndBefore(desde);
        }
        await repo.SavePriceChangesAsync(nuevo, ct);

        return new PriceListItemDto(
            precio.Id, item.Id, item.Code, item.Name, precio.Price,
            precio.MinPrice, precio.DiscountPctMax, precio.ValidFrom, precio.ValidTo,
            InEffect: precio.IsInEffectOn(today));
    }
}

/// <summary>
/// Quita un cobrable de un tarifario desde hoy: deja de regir y vuelve a la regla general (otra
/// lista o el precio base). Lo ya cobrado no cambia.
/// </summary>
public sealed class RemovePriceHandler(IBillingCatalogRepository repo, IClinicClock clock)
{
    /// <returns>False si la lista no existe o el cobrable no tenía precio vigente ni futuro en ella.</returns>
    public async Task<bool> HandleAsync(
        Guid orgId, Guid priceListId, Guid billableItemId, LocationScope? scope = null, CancellationToken ct = default)
    {
        if (await repo.GetPriceListAsync(orgId, priceListId, ct) is not { } lista)
        {
            return false;
        }
        PriceListMapper.EnsureEditable(lista, scope);
        var today = clock.Today();
        var cambio = false;
        foreach (var precio in await repo.ListPricesForItemForUpdateAsync(orgId, priceListId, billableItemId, ct))
        {
            cambio |= precio.EndBefore(today);
        }
        if (cambio)
        {
            await repo.SavePriceChangesAsync(null, ct);
        }
        return cambio;
    }
}

public sealed record UpdatePriceListCommand(
    Guid OrganizationId,
    Guid PriceListId,
    string Name,
    int Priority,
    DateOnly? ValidTo,
    LocationScope? Scope = null);

/// <summary>Corrige nombre, prioridad y fin de vigencia de un tarifario (ver <see cref="PriceList.Update"/>).</summary>
public sealed class UpdatePriceListHandler(
    IBillingCatalogRepository repo, ILocationRepository locations, IClinicClock clock)
{
    public async Task<PriceListDto?> HandleAsync(UpdatePriceListCommand cmd, CancellationToken ct = default)
    {
        var lista = await repo.GetPriceListForUpdateAsync(cmd.OrganizationId, cmd.PriceListId, ct);
        if (lista is null)
        {
            return null;
        }
        PriceListMapper.EnsureEditable(lista, cmd.Scope);
        lista.Update(cmd.Name, cmd.Priority, cmd.ValidTo);
        await repo.SavePriceChangesAsync(null, ct);

        var sedes = (await locations.ListAsync(cmd.OrganizationId, activeOnly: false, ct)).ToDictionary(s => s.Id, s => s.Name);
        return PriceListMapper.ToDto(lista, clock.Today(), sedes, cmd.Scope);
    }
}

/// <summary>Una fila del editor: el cobrable, su precio base y su precio en la lista.</summary>
/// <param name="Price">Precio que rige hoy en la lista; null = el cobrable no está en la lista.</param>
/// <param name="NextPrice">Precio programado que todavía no empieza, si lo hay.</param>
public sealed record PriceListEditorRowDto(
    BillableItemDto Item,
    decimal? Price,
    decimal? MinPrice,
    DateOnly? PriceFrom,
    DateOnly? PriceTo,
    decimal? NextPrice,
    DateOnly? NextFrom);

public sealed record PriceListEditorDto(PriceListDto List, IReadOnlyList<PriceListEditorRowDto> Rows);

/// <summary>
/// El tarifario como planilla: <b>todos</b> los cobrables activos, con su precio base y el de la
/// lista. Mostrar solo lo que ya tiene precio escondía justo lo que falta cargar.
/// </summary>
public sealed class GetPriceListEditorHandler(
    IBillingCatalogRepository repo, ILocationRepository locations, IClinicClock clock)
{
    /// <summary>Tope de cobrables. Muy por encima de una clínica real; existe para no traer sin fin.</summary>
    private const int MaxItems = 5000;

    public async Task<PriceListEditorDto?> HandleAsync(
        Guid orgId, Guid priceListId, LocationScope? editScope = null, CancellationToken ct = default)
    {
        var lista = await repo.GetPriceListAsync(orgId, priceListId, ct);
        if (lista is null)
        {
            return null;
        }
        var today = clock.Today();
        var precios = (await repo.ListPriceListItemsAsync(orgId, priceListId, ct))
            .Where(p => !p.IsVoided)
            .ToLookup(p => p.BillableItemId);
        var items = await repo.SearchItemsAsync(orgId, null, activeOnly: true, limit: MaxItems, ct);

        var filas = items.Select(i =>
        {
            var suyos = precios[i.Id];
            var vigente = suyos.Where(p => p.IsInEffectOn(today))
                .OrderByDescending(p => p.ValidFrom).ThenByDescending(p => p.CreatedAt).FirstOrDefault();
            var proximo = suyos.Where(p => p.ValidFrom > today).OrderBy(p => p.ValidFrom).FirstOrDefault();
            return new PriceListEditorRowDto(
                BillableItemMapper.ToDto(i),
                vigente?.Price, vigente?.MinPrice, vigente?.ValidFrom, vigente?.ValidTo,
                proximo?.Price, proximo?.ValidFrom);
        }).ToList();

        var sedes = (await locations.ListAsync(orgId, activeOnly: false, ct)).ToDictionary(s => s.Id, s => s.Name);
        return new PriceListEditorDto(PriceListMapper.ToDto(lista, today, sedes, editScope), filas);
    }
}
