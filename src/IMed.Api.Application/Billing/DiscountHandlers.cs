using IMed.Api.Application.Abstractions;
using IMed.Api.Application.Authorization;
using IMed.Api.Domain.Billing.Accounts;
using IMed.Api.Domain.Billing.Catalog;
using IMed.Api.Domain.Billing.Discounts;

namespace IMed.Api.Application.Billing;

// ── Catálogo ────────────────────────────────────────────────────────────────

public sealed record DiscountDto(
    Guid Id,
    string Code,
    string Name,
    string Kind,
    string ValueMode,
    decimal? Value,
    bool RequiresAuthorization,
    string Level,
    bool Stackable,
    string? ReferenceLabel,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    IReadOnlyList<Guid> LocationIds,
    IReadOnlyList<string> ItemKinds,
    IReadOnlyList<Guid> BillableItemIds,
    bool Active,
    bool InEffect,
    bool Editable);

internal static class DiscountMapper
{
    public static DiscountDto ToDto(Discount d, DateOnly today, LocationScope? editScope) => new(
        d.Id, d.Code, d.Name, d.Kind.ToString(), d.ValueMode.ToString(), d.Value, d.RequiresAuthorization,
        d.Level.ToString(), d.Stackable, d.ReferenceLabel, d.ValidFrom, d.ValidTo,
        d.LocationIds, d.ItemKinds.Select(k => k.ToString()).ToList(), d.BillableItemIds,
        d.Active, d.IsInEffectOn(today), CanEdit(d.LocationIds, editScope));

    /// <summary>
    /// Un descuento de todas las sedes lo mantiene solo quien tiene alcance de organización; uno de
    /// ciertas sedes, quien tiene asignadas todas esas sedes.
    /// </summary>
    public static bool CanEdit(IReadOnlyCollection<Guid> locationIds, LocationScope? scope) =>
        scope is null || scope.IsOrganization
        || (locationIds.Count > 0 && locationIds.All(id => scope.Allows(id)));

    public static void EnsureEditable(IReadOnlyCollection<Guid> locationIds, LocationScope? scope, string name)
    {
        if (CanEdit(locationIds, scope))
        {
            return;
        }
        throw new OutOfLocationScopeException(locationIds.Count == 0
            ? $"El descuento «{name}» vale en todas las sedes: solo lo mantiene un administrador o alguien con descuentos de toda la organización."
            : $"El descuento «{name}» incluye sedes que usted no tiene asignadas: solo puede mantener descuentos de sus sedes.");
    }

    public static T ParseEnum<T>(string? raw, string field) where T : struct, Enum =>
        Enum.TryParse<T>(raw, ignoreCase: true, out var v) && Enum.IsDefined(v)
            ? v
            : throw new ArgumentException($"Valor no reconocido para {field}: '{raw}'.", field);
}

public sealed class ListDiscountsHandler(IDiscountRepository repo, IClinicClock clock)
{
    /// <param name="editScope">Alcance de quien mira para mantener descuentos; decide <c>Editable</c>.</param>
    public async Task<IReadOnlyList<DiscountDto>> HandleAsync(
        Guid orgId, bool activeOnly, LocationScope? editScope = null, CancellationToken ct = default)
    {
        var today = clock.Today();
        return (await repo.ListAsync(orgId, activeOnly, ct))
            .Select(d => DiscountMapper.ToDto(d, today, editScope))
            .ToList();
    }
}

/// <param name="Id">Null para crear.</param>
public sealed record SaveDiscountCommand(
    Guid OrganizationId,
    Guid? Id,
    string? Code,
    string Name,
    string Kind,
    string ValueMode,
    decimal? Value,
    bool RequiresAuthorization,
    string Level,
    bool Stackable,
    string? ReferenceLabel,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    IReadOnlyList<Guid>? LocationIds,
    IReadOnlyList<string>? ItemKinds,
    IReadOnlyList<Guid>? BillableItemIds,
    bool Active = true,
    LocationScope? Scope = null);

/// <summary>Crea o modifica un descuento del catálogo.</summary>
public sealed class SaveDiscountHandler(
    IDiscountRepository repo, ILocationRepository locations, IBillingCatalogRepository catalog, IClinicClock clock)
{
    public async Task<DiscountDto> HandleAsync(SaveDiscountCommand cmd, CancellationToken ct = default)
    {
        var kind = DiscountMapper.ParseEnum<DiscountKind>(cmd.Kind, "kind");
        var mode = DiscountMapper.ParseEnum<DiscountValueMode>(cmd.ValueMode, "valueMode");
        var level = DiscountMapper.ParseEnum<DiscountLevel>(cmd.Level, "level");
        var kinds = (cmd.ItemKinds ?? []).Select(k => DiscountMapper.ParseEnum<BillableItemKind>(k, "itemKinds")).ToList();
        var sedes = (cmd.LocationIds ?? []).Distinct().ToList();
        var items = (cmd.BillableItemIds ?? []).Distinct().ToList();

        var propias = (await locations.ListAsync(cmd.OrganizationId, activeOnly: false, ct)).Select(l => l.Id).ToHashSet();
        if (sedes.FirstOrDefault(s => !propias.Contains(s)) is var ajena && ajena != Guid.Empty)
        {
            throw new ArgumentException("Una de las sedes no es de la organización.", nameof(cmd));
        }
        foreach (var itemId in items)
        {
            if (await catalog.GetItemAsync(cmd.OrganizationId, itemId, ct) is null)
            {
                throw new ArgumentException("Uno de los cobrables no existe.", nameof(cmd));
            }
        }

        // Lo que quedaría tiene que estar dentro del alcance de quien lo guarda.
        DiscountMapper.EnsureEditable(sedes, cmd.Scope, cmd.Name);

        Discount descuento;
        if (cmd.Id is { } id)
        {
            descuento = await repo.GetForUpdateAsync(cmd.OrganizationId, id, ct)
                ?? throw new KeyNotFoundException("El descuento no existe.");
            // Y lo que había también: no se "adopta" un descuento ajeno quitándole sedes.
            DiscountMapper.EnsureEditable(descuento.LocationIds, cmd.Scope, descuento.Name);
            descuento.Update(cmd.Name, kind, mode, cmd.Value, cmd.RequiresAuthorization, level, cmd.Stackable,
                cmd.ReferenceLabel, cmd.ValidFrom, cmd.ValidTo, sedes, kinds, items, cmd.Active);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(cmd.Code))
            {
                throw new ArgumentException("El código es obligatorio.", nameof(cmd));
            }
            if (await repo.CodeExistsAsync(cmd.OrganizationId, cmd.Code.Trim().ToUpperInvariant(), ct))
            {
                throw new ArgumentException($"Ya hay un descuento con el código {cmd.Code.Trim().ToUpperInvariant()}.", nameof(cmd));
            }
            descuento = Discount.Create(cmd.OrganizationId, cmd.Code, cmd.Name, kind, mode, cmd.Value,
                cmd.RequiresAuthorization, level, cmd.Stackable, cmd.ReferenceLabel, cmd.ValidFrom, cmd.ValidTo,
                sedes, kinds, items);
            repo.Add(descuento);
        }

        await repo.SaveChangesAsync(ct);
        return DiscountMapper.ToDto(descuento, clock.Today(), cmd.Scope);
    }
}

// ── Descuentos aplicados ────────────────────────────────────────────────────

public sealed record ChargeDiscountDto(
    Guid Id,
    Guid AccountId,
    Guid ChargeId,
    string? ChargeDescription,
    Guid DiscountId,
    string DiscountCode,
    string DiscountName,
    string Kind,
    decimal Value,
    decimal Amount,
    string Level,
    Guid? GroupId,
    string? Reference,
    string? Note,
    string Status,
    Guid LocationId,
    Guid AppliedBy,
    DateTimeOffset AppliedAt,
    Guid? AuthorizedBy,
    DateTimeOffset? AuthorizedAt,
    Guid? RejectedBy,
    DateTimeOffset? RejectedAt,
    string? RejectionReason,
    Guid? RemovedBy,
    DateTimeOffset? RemovedAt,
    string? PartyName = null);

/// <summary>Lo que devuelve aplicar un descuento: una línea, o todas las de uno a la factura.</summary>
public sealed record ApplyDiscountResult(IReadOnlyList<ChargeDiscountDto> Lines, bool PendingAuthorization, decimal Total);

internal static class ChargeDiscountMapper
{
    public static ChargeDiscountDto ToDto(ChargeDiscount d, string? chargeDescription = null, string? partyName = null) => new(
        d.Id, d.AccountId, d.ChargeId, chargeDescription, d.DiscountId, d.DiscountCode, d.DiscountName,
        d.Kind.ToString(), d.Value, d.Amount, d.Level.ToString(), d.GroupId, d.Reference, d.Note,
        d.Status.ToString(), d.LocationId, d.AppliedBy, d.AppliedAt, d.AuthorizedBy, d.AuthorizedAt,
        d.RejectedBy, d.RejectedAt, d.RejectionReason, d.RemovedBy, d.RemovedAt, partyName);
}

/// <summary>
/// Reglas comunes para aplicar descuentos y para volver a sumar los de un cargo.
/// </summary>
internal static class DiscountRules
{
    /// <summary>
    /// Vuelve a fijar el acumulado del cargo a partir de sus descuentos vivos. Se llama después de
    /// cualquier cambio, en la misma unidad de trabajo.
    /// </summary>
    public static void Recompute(BillingCharge cargo, IEnumerable<ChargeDiscount> vivos)
    {
        var propios = vivos.Where(d => d.ChargeId == cargo.Id && d.IsLive).ToList();
        var aplicados = propios.Where(d => d.Status == ChargeDiscountStatus.Applied).ToList();
        var autorizo = aplicados.Where(d => d.AuthorizedBy is not null)
            .OrderBy(d => d.AuthorizedAt).LastOrDefault()?.AuthorizedBy;
        cargo.SetDiscounts(
            aplicados.Sum(d => d.Amount),
            propios.Any(d => d.Status == ChargeDiscountStatus.Pending),
            autorizo);
    }

    /// <summary>
    /// ¿Se puede aplicar este descuento a este cargo? No mira el monto: eso depende de cómo se
    /// reparta. Devuelve el motivo si no se puede.
    /// </summary>
    public static string? CheckEligible(
        Discount descuento, BillingCharge cargo, BillableItemKind itemKind, IReadOnlyList<ChargeDiscount> vivosDelCargo)
    {
        if (cargo.Status != ChargeStatus.Captured)
        {
            return $"«{cargo.DescriptionSnapshot}» ya está facturado: se corrige con una nota de crédito.";
        }
        if (cargo.PricePending)
        {
            return $"«{cargo.DescriptionSnapshot}» todavía no tiene precio: no se le puede descontar.";
        }
        if (!descuento.AppliesToLocation(cargo.LocationId))
        {
            return $"«{descuento.Name}» no vale en la sede donde se prestó «{cargo.DescriptionSnapshot}».";
        }
        if (!descuento.AppliesToItem(cargo.BillableItemId, itemKind))
        {
            return $"«{descuento.Name}» no aplica a «{cargo.DescriptionSnapshot}».";
        }
        if (vivosDelCargo.Any(d => d.DiscountId == descuento.Id))
        {
            return $"«{cargo.DescriptionSnapshot}» ya tiene el descuento «{descuento.Name}».";
        }
        if (vivosDelCargo.Count > 0 && (!descuento.Stackable || vivosDelCargo.Any(d => !d.Stackable)))
        {
            return $"«{cargo.DescriptionSnapshot}» ya tiene el descuento «{vivosDelCargo[0].DiscountName}» " +
                   "y no se pueden combinar. Quite el que tiene para aplicar otro.";
        }
        return null;
    }

    /// <summary>
    /// Lo que todavía se puede descontar de la línea sin pasar del piso. Cuenta también los
    /// descuentos por autorizar: si se aprueban, el piso tiene que seguir en pie.
    /// </summary>
    public static decimal Room(BillingCharge cargo, IReadOnlyList<ChargeDiscount> vivosDelCargo) =>
        Math.Max(0m, cargo.GrossAmount - vivosDelCargo.Sum(d => d.Amount) - cargo.FloorAmount);

    public static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    public static string FloorMessage(BillingCharge cargo) => cargo.MinUnitPrice is { } piso
        ? $"El descuento deja «{cargo.DescriptionSnapshot}» por debajo del precio mínimo del tarifario ({piso:N2} por unidad)."
        : $"El descuento supera el importe de «{cargo.DescriptionSnapshot}».";
}

/// <param name="AuthorizeScope">
/// Dónde puede autorizar descuentos quien aplica (<see cref="LocationScope.None"/> si no puede). Si
/// alcanza a la sede del cargo, el descuento entra en firme con él como autorizante.
/// </param>
public sealed record ApplyLineDiscountCommand(
    Guid OrganizationId,
    Guid ChargeId,
    Guid DiscountId,
    decimal? Value,
    string? Reference,
    string? Note,
    Guid UserId,
    LocationScope AuthorizeScope);

/// <summary>Aplica un descuento del catálogo a una línea de la cuenta.</summary>
public sealed class ApplyLineDiscountHandler(
    IBillingAccountRepository accounts, IBillingCatalogRepository catalog, IDiscountRepository repo, IClinicClock clock)
{
    public async Task<ApplyDiscountResult> HandleAsync(ApplyLineDiscountCommand cmd, CancellationToken ct = default)
    {
        var cargo = await accounts.GetChargeForUpdateAsync(cmd.OrganizationId, cmd.ChargeId, ct)
            ?? throw new KeyNotFoundException("El cargo no existe.");
        var descuento = await DiscountLookup.GetUsableAsync(repo, cmd.OrganizationId, cmd.DiscountId, DiscountLevel.Line, clock, ct);
        var item = await catalog.GetItemAsync(cmd.OrganizationId, cargo.BillableItemId, ct)
            ?? throw new InvalidOperationException("El cobrable del cargo ya no existe.");

        var vivos = await repo.ListLiveForChargesForUpdateAsync(cmd.OrganizationId, [cargo.Id], ct);
        if (DiscountRules.CheckEligible(descuento, cargo, item.Kind, vivos) is { } motivo)
        {
            throw new InvalidOperationException(motivo);
        }

        var (valor, rechazo) = descuento.ResolveValue(cmd.Value);
        if (rechazo is not null)
        {
            throw new ArgumentException(rechazo, nameof(cmd));
        }
        var monto = descuento.Kind == DiscountKind.Percent
            ? DiscountRules.Round(cargo.GrossAmount * valor!.Value / 100m)
            : valor!.Value;
        if (monto <= 0)
        {
            throw new InvalidOperationException($"«{descuento.Name}» no resta nada en «{cargo.DescriptionSnapshot}».");
        }
        if (monto > DiscountRules.Room(cargo, vivos))
        {
            throw new InvalidOperationException(DiscountRules.FloorMessage(cargo));
        }

        var aplicado = ChargeDiscount.Apply(
            cmd.OrganizationId, cargo.AccountId, cargo.Id, cargo.LocationId, descuento, valor.Value, monto,
            DiscountLevel.Line, cmd.UserId, selfAuthorized: cmd.AuthorizeScope.Allows(cargo.LocationId),
            reference: cmd.Reference, note: cmd.Note);
        repo.Add(aplicado);
        DiscountRules.Recompute(cargo, [.. vivos, aplicado]);
        await repo.SaveChangesAsync(ct);

        return new ApplyDiscountResult(
            [ChargeDiscountMapper.ToDto(aplicado, cargo.DescriptionSnapshot)],
            aplicado.Status == ChargeDiscountStatus.Pending, aplicado.Amount);
    }
}

/// <param name="ChargeIds">
/// Las líneas que se van a facturar. Null = todas las pendientes de facturar de la cuenta a las
/// que el descuento aplica.
/// </param>
public sealed record ApplyInvoiceDiscountCommand(
    Guid OrganizationId,
    Guid AccountId,
    Guid DiscountId,
    decimal? Value,
    string? Reference,
    string? Note,
    Guid UserId,
    LocationScope AuthorizeScope,
    IReadOnlyList<Guid>? ChargeIds = null);

/// <summary>
/// Aplica un descuento a la factura completa. Como el impuesto se calcula por línea, el descuento
/// se reparte: un porcentaje se aplica igual a cada línea; un monto, en proporción a lo que cada
/// línea todavía vale, y el redondeo lo absorbe la última.
/// </summary>
public sealed class ApplyInvoiceDiscountHandler(
    IBillingAccountRepository accounts, IBillingCatalogRepository catalog, IDiscountRepository repo, IClinicClock clock)
{
    public async Task<ApplyDiscountResult> HandleAsync(ApplyInvoiceDiscountCommand cmd, CancellationToken ct = default)
    {
        var descuento = await DiscountLookup.GetUsableAsync(repo, cmd.OrganizationId, cmd.DiscountId, DiscountLevel.Invoice, clock, ct);
        var cargos = (await accounts.ListCapturedChargesForUpdateAsync(cmd.OrganizationId, cmd.AccountId, ct))
            .Where(c => cmd.ChargeIds is null || cmd.ChargeIds.Contains(c.Id))
            .ToList();
        if (cmd.ChargeIds is { } pedidos && pedidos.Except(cargos.Select(c => c.Id)).Any())
        {
            throw new InvalidOperationException("Alguna de las líneas ya no está pendiente de facturar en esta cuenta.");
        }
        if (cargos.Count == 0)
        {
            throw new InvalidOperationException("La cuenta no tiene nada pendiente de facturar.");
        }
        if (cargos.FirstOrDefault(c => c.PricePending) is { } sinPrecio)
        {
            throw new InvalidOperationException(
                $"«{sinPrecio.DescriptionSnapshot}» todavía no tiene precio: fíjelo antes de descontar la factura.");
        }

        var vivos = await repo.ListLiveForChargesForUpdateAsync(cmd.OrganizationId, cargos.Select(c => c.Id).ToList(), ct);
        var elegibles = new List<(BillingCharge Cargo, List<ChargeDiscount> Vivos)>();
        string? primerMotivo = null;
        foreach (var cargo in cargos)
        {
            var item = await catalog.GetItemAsync(cmd.OrganizationId, cargo.BillableItemId, ct);
            var propios = vivos.Where(v => v.ChargeId == cargo.Id).ToList();
            var motivo = item is null ? "El cobrable ya no existe." : DiscountRules.CheckEligible(descuento, cargo, item.Kind, propios);
            if (motivo is null)
            {
                elegibles.Add((cargo, propios));
            }
            else if (cmd.ChargeIds is not null)
            {
                // Si eligieron las líneas, todas tienen que poder llevarlo: si no, la factura no
                // saldría con el descuento que el cajero le dijo al paciente.
                throw new InvalidOperationException(motivo);
            }
            primerMotivo ??= motivo;
        }
        if (elegibles.Count == 0)
        {
            throw new InvalidOperationException(primerMotivo ?? $"«{descuento.Name}» no aplica a nada de esta cuenta.");
        }

        var (valor, rechazo) = descuento.ResolveValue(cmd.Value);
        if (rechazo is not null)
        {
            throw new ArgumentException(rechazo, nameof(cmd));
        }

        var montos = Repartir(descuento, valor!.Value, elegibles);

        // Uno a la factura entra en firme solo si quien lo aplica puede autorizar en todas las
        // sedes de las líneas: se autoriza como uno solo.
        var autoAutoriza = elegibles.All(e => cmd.AuthorizeScope.Allows(e.Cargo.LocationId));
        var grupo = Guid.CreateVersion7();
        var lineas = new List<(ChargeDiscount Aplicado, BillingCharge Cargo)>();
        for (var i = 0; i < elegibles.Count; i++)
        {
            var (cargo, propios) = elegibles[i];
            if (montos[i] <= 0)
            {
                continue;
            }
            if (montos[i] > DiscountRules.Room(cargo, propios))
            {
                throw new InvalidOperationException(DiscountRules.FloorMessage(cargo));
            }
            var aplicado = ChargeDiscount.Apply(
                cmd.OrganizationId, cargo.AccountId, cargo.Id, cargo.LocationId, descuento, valor.Value, montos[i],
                DiscountLevel.Invoice, cmd.UserId, autoAutoriza, grupo, cmd.Reference, cmd.Note);
            repo.Add(aplicado);
            DiscountRules.Recompute(cargo, [.. propios, aplicado]);
            lineas.Add((aplicado, cargo));
        }
        if (lineas.Count == 0)
        {
            throw new InvalidOperationException($"«{descuento.Name}» no resta nada en esta cuenta.");
        }

        await repo.SaveChangesAsync(ct);
        return new ApplyDiscountResult(
            lineas.Select(l => ChargeDiscountMapper.ToDto(l.Aplicado, l.Cargo.DescriptionSnapshot)).ToList(),
            lineas[0].Aplicado.Status == ChargeDiscountStatus.Pending,
            lineas.Sum(l => l.Aplicado.Amount));
    }

    private static decimal[] Repartir(
        Discount descuento, decimal valor, IReadOnlyList<(BillingCharge Cargo, List<ChargeDiscount> Vivos)> elegibles)
    {
        if (descuento.Kind == DiscountKind.Percent)
        {
            return elegibles.Select(e => DiscountRules.Round(e.Cargo.GrossAmount * valor / 100m)).ToArray();
        }

        // Monto: en proporción a lo que cada línea vale después de sus otros descuentos.
        var bases = elegibles.Select(e => Math.Max(0m, e.Cargo.GrossAmount - e.Vivos.Sum(v => v.Amount))).ToArray();
        var total = bases.Sum();
        if (valor > total)
        {
            throw new InvalidOperationException($"El descuento ({valor:N2}) es mayor que lo que se va a facturar ({total:N2}).");
        }
        var montos = new decimal[bases.Length];
        var asignado = 0m;
        var ultima = Array.FindLastIndex(bases, b => b > 0);
        for (var i = 0; i < bases.Length; i++)
        {
            if (bases[i] <= 0)
            {
                continue;
            }
            montos[i] = i == ultima ? valor - asignado : DiscountRules.Round(valor * bases[i] / total);
            asignado += montos[i];
        }
        return montos;
    }
}

internal static class DiscountLookup
{
    public static async Task<Discount> GetUsableAsync(
        IDiscountRepository repo, Guid orgId, Guid discountId, DiscountLevel level, IClinicClock clock, CancellationToken ct)
    {
        var descuento = await repo.GetForUpdateAsync(orgId, discountId, ct)
            ?? throw new KeyNotFoundException("El descuento no existe.");
        if (!descuento.IsInEffectOn(clock.Today()))
        {
            throw new InvalidOperationException(descuento.Active
                ? $"«{descuento.Name}» no está vigente hoy."
                : $"«{descuento.Name}» está desactivado.");
        }
        if (!descuento.AllowsLevel(level))
        {
            throw new InvalidOperationException(level == DiscountLevel.Line
                ? $"«{descuento.Name}» se aplica a la factura completa, no a una línea."
                : $"«{descuento.Name}» se aplica a una línea, no a la factura completa.");
        }
        return descuento;
    }

    /// <summary>El descuento aplicado y, si es de factura, todas sus líneas.</summary>
    public static async Task<IReadOnlyList<ChargeDiscount>> GetWithGroupAsync(
        IDiscountRepository repo, Guid orgId, Guid id, CancellationToken ct)
    {
        var aplicado = await repo.GetAppliedForUpdateAsync(orgId, id, ct)
            ?? throw new KeyNotFoundException("El descuento aplicado no existe.");
        return aplicado.GroupId is { } grupo
            ? await repo.ListGroupForUpdateAsync(orgId, grupo, ct)
            : [aplicado];
    }

    /// <summary>Recalcula los cargos tocados y guarda todo junto.</summary>
    public static async Task RecomputeAndSaveAsync(
        IBillingAccountRepository accounts, IDiscountRepository repo, Guid orgId,
        IReadOnlyList<ChargeDiscount> tocados, CancellationToken ct)
    {
        var ids = tocados.Select(t => t.ChargeId).Distinct().ToList();
        var vivos = await repo.ListLiveForChargesForUpdateAsync(orgId, ids, ct);
        foreach (var id in ids)
        {
            var cargo = await accounts.GetChargeForUpdateAsync(orgId, id, ct)
                ?? throw new InvalidOperationException("El cargo del descuento ya no existe.");
            // Los rastreados ya traen el cambio de estado; se filtra por vivos en Recompute.
            DiscountRules.Recompute(cargo, vivos.Concat(tocados).DistinctBy(d => d.Id));
        }
        await repo.SaveChangesAsync(ct);
    }
}

/// <summary>Quita un descuento (y, si es de factura, todas sus líneas) antes de facturar.</summary>
public sealed class RemoveChargeDiscountHandler(IBillingAccountRepository accounts, IDiscountRepository repo)
{
    public async Task HandleAsync(Guid orgId, Guid id, Guid userId, CancellationToken ct = default)
    {
        var lineas = await DiscountLookup.GetWithGroupAsync(repo, orgId, id, ct);
        foreach (var linea in lineas.Where(l => l.IsLive))
        {
            linea.Remove(userId);
        }
        await DiscountLookup.RecomputeAndSaveAsync(accounts, repo, orgId, lineas, ct);
    }
}

/// <summary>Autoriza o rechaza un descuento que esperaba autorización.</summary>
public sealed class DecideChargeDiscountHandler(IBillingAccountRepository accounts, IDiscountRepository repo)
{
    public async Task<IReadOnlyList<ChargeDiscountDto>> HandleAsync(
        Guid orgId, Guid id, Guid userId, bool approve, string? reason, LocationScope scope, CancellationToken ct = default)
    {
        var lineas = await DiscountLookup.GetWithGroupAsync(repo, orgId, id, ct);
        if (lineas.All(l => l.Status != ChargeDiscountStatus.Pending))
        {
            throw new InvalidOperationException("Este descuento no está esperando autorización.");
        }
        foreach (var linea in lineas)
        {
            scope.EnsureAllows(linea.LocationId, approve ? "autorizar este descuento" : "rechazar este descuento");
        }
        foreach (var linea in lineas.Where(l => l.Status == ChargeDiscountStatus.Pending))
        {
            if (approve)
            {
                linea.Authorize(userId);
            }
            else
            {
                linea.Reject(userId, reason ?? string.Empty);
            }
        }
        await DiscountLookup.RecomputeAndSaveAsync(accounts, repo, orgId, lineas, ct);
        return lineas.Select(l => ChargeDiscountMapper.ToDto(l)).ToList();
    }
}

/// <summary>Los descuentos de una cuenta, en cualquier estado.</summary>
public sealed class ListAccountDiscountsHandler(IBillingAccountRepository accounts, IDiscountRepository repo)
{
    public async Task<IReadOnlyList<ChargeDiscountDto>> HandleAsync(Guid orgId, Guid accountId, CancellationToken ct = default)
    {
        var cargos = (await accounts.ListChargesAsync(orgId, accountId, ct)).ToDictionary(c => c.Id, c => c.DescriptionSnapshot);
        return (await repo.ListByAccountAsync(orgId, accountId, ct))
            .Select(d => ChargeDiscountMapper.ToDto(d, cargos.GetValueOrDefault(d.ChargeId)))
            .ToList();
    }
}

/// <summary>
/// La bandeja de quien autoriza: los descuentos que esperan, de las sedes donde puede autorizar.
/// Uno a la factura sale una sola vez, con el total de sus líneas.
/// </summary>
public sealed class ListPendingDiscountsHandler(
    IBillingAccountRepository accounts, IPartyRepository parties, IDiscountRepository repo)
{
    public async Task<IReadOnlyList<ChargeDiscountDto>> HandleAsync(Guid orgId, LocationScope scope, CancellationToken ct = default)
    {
        var pendientes = (await repo.ListPendingAsync(orgId, ct)).Where(p => scope.Allows(p.LocationId)).ToList();
        var resultado = new List<ChargeDiscountDto>();
        var nombres = new Dictionary<Guid, string?>();
        foreach (var grupo in pendientes.GroupBy(p => p.GroupId ?? p.Id))
        {
            var primero = grupo.First();
            if (!nombres.TryGetValue(primero.AccountId, out var paciente))
            {
                var cuenta = await accounts.GetAccountAsync(orgId, primero.AccountId, ct);
                paciente = cuenta is null ? null : (await parties.GetAsync(orgId, cuenta.PartyId, ct))?.LegalName;
                nombres[primero.AccountId] = paciente;
            }
            string? detalle;
            if (grupo.Count() == 1)
            {
                detalle = (await accounts.GetChargeAsync(orgId, primero.ChargeId, ct))?.DescriptionSnapshot;
            }
            else
            {
                detalle = $"Factura completa ({grupo.Count()} líneas)";
            }
            resultado.Add(ChargeDiscountMapper.ToDto(primero, detalle, paciente) with { Amount = grupo.Sum(g => g.Amount) });
        }
        return resultado;
    }
}
