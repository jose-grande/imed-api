using IMed.Api.Domain.Billing.Catalog;

namespace IMed.Api.Domain.Billing.Discounts;

/// <summary>Cómo se expresa el descuento.</summary>
public enum DiscountKind
{
    /// <summary>Un porcentaje del importe de la línea.</summary>
    Percent = 0,

    /// <summary>Un monto en la moneda de la organización.</summary>
    Amount = 1,
}

/// <summary>Quién pone el valor.</summary>
public enum DiscountValueMode
{
    /// <summary>El valor está en el catálogo: 25 %, L 100.</summary>
    Fixed = 0,

    /// <summary>Lo escribe quien aplica el descuento, hasta el máximo del catálogo si lo hay.</summary>
    Open = 1,
}

/// <summary>Dónde se puede aplicar.</summary>
public enum DiscountLevel
{
    /// <summary>A un servicio de la cuenta.</summary>
    Line = 0,

    /// <summary>A todo lo que se va a facturar, repartido entre las líneas.</summary>
    Invoice = 1,

    /// <summary>En los dos lugares.</summary>
    Both = 2,
}

/// <summary>
/// Un descuento del catálogo de la organización.
///
/// <para><b>El sistema no trae ninguno.</b> Cada organización registra los suyos —tercera edad,
/// cortesía, campaña de temporada— con las reglas de su país y su negocio. Un descuento fijo en el
/// código serviría para un país y estorbaría en los demás.</para>
///
/// <para><b>No se borra: se desactiva.</b> Las facturas emitidas lo nombran y tienen que poder
/// explicarse años después. Por la misma razón, cada descuento aplicado congela su nombre y su
/// valor (<see cref="ChargeDiscount"/>): cambiar el catálogo no cambia lo ya aplicado.</para>
/// </summary>
public sealed class Discount
{
    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public string Code { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public DiscountKind Kind { get; private set; }
    public DiscountValueMode ValueMode { get; private set; }

    /// <summary>
    /// Fijo: el valor que se aplica. Abierto: el máximo que se puede escribir; null = sin máximo
    /// propio (hasta el 100 % o hasta el importe de la línea).
    /// </summary>
    public decimal? Value { get; private set; }

    /// <summary>
    /// Pide la aprobación de alguien con permiso de autorizar descuentos. Quien tiene ese permiso
    /// y lo aplica queda registrado como el que lo autorizó.
    /// </summary>
    public bool RequiresAuthorization { get; private set; }

    public DiscountLevel Level { get; private set; }

    /// <summary>Si una línea puede llevarlo junto con otro descuento.</summary>
    public bool Stackable { get; private set; }

    /// <summary>
    /// Si no es null, el dato que hay que anotar al aplicarlo, y cómo se llama en pantalla:
    /// "Número de carné", "Convenio". Null = no pide referencia.
    /// </summary>
    public string? ReferenceLabel { get; private set; }

    public DateOnly? ValidFrom { get; private set; }
    public DateOnly? ValidTo { get; private set; }

    /// <summary>Sedes donde vale. Vacío = todas.</summary>
    public List<Guid> LocationIds { get; private set; } = [];

    /// <summary>Clases de cobrable a las que aplica (servicio, producto…). Vacío = no filtra por clase.</summary>
    public List<BillableItemKind> ItemKinds { get; private set; } = [];

    /// <summary>Cobrables puntuales a los que aplica. Vacío = no filtra por cobrable.</summary>
    public List<Guid> BillableItemIds { get; private set; } = [];

    public bool Active { get; private set; } = true;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private Discount() { }

    public static Discount Create(
        Guid organizationId,
        string code,
        string name,
        DiscountKind kind,
        DiscountValueMode valueMode,
        decimal? value,
        bool requiresAuthorization,
        DiscountLevel level,
        bool stackable,
        string? referenceLabel = null,
        DateOnly? validFrom = null,
        DateOnly? validTo = null,
        IEnumerable<Guid>? locationIds = null,
        IEnumerable<BillableItemKind>? itemKinds = null,
        IEnumerable<Guid>? billableItemIds = null,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("El código es obligatorio.", nameof(code));
        }
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var d = new Discount
        {
            Id = Guid.CreateVersion7(now),
            OrganizationId = organizationId,
            Code = code.Trim().ToUpperInvariant(),
            CreatedAt = now,
        };
        d.Update(name, kind, valueMode, value, requiresAuthorization, level, stackable, referenceLabel,
            validFrom, validTo, locationIds, itemKinds, billableItemIds, active: true, timeProvider);
        return d;
    }

    /// <summary>
    /// Cambia las reglas. Lo ya aplicado no cambia: cada <see cref="ChargeDiscount"/> congeló su
    /// nombre, su valor y su monto.
    /// </summary>
    public void Update(
        string name,
        DiscountKind kind,
        DiscountValueMode valueMode,
        decimal? value,
        bool requiresAuthorization,
        DiscountLevel level,
        bool stackable,
        string? referenceLabel,
        DateOnly? validFrom,
        DateOnly? validTo,
        IEnumerable<Guid>? locationIds,
        IEnumerable<BillableItemKind>? itemKinds,
        IEnumerable<Guid>? billableItemIds,
        bool active,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("El nombre es obligatorio: es lo que sale en la factura.", nameof(name));
        }
        if (valueMode == DiscountValueMode.Fixed && value is null)
        {
            throw new ArgumentException("Un descuento fijo necesita su valor.", nameof(value));
        }
        if (value is { } v)
        {
            if (v <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "El valor tiene que ser mayor que cero.");
            }
            if (kind == DiscountKind.Percent && v > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Un porcentaje no puede pasar de 100.");
            }
        }
        if (validFrom is { } desde && validTo is { } hasta && hasta < desde)
        {
            throw new ArgumentException("La vigencia termina antes de empezar.", nameof(validTo));
        }

        Name = name.Trim();
        Kind = kind;
        ValueMode = valueMode;
        Value = value;
        RequiresAuthorization = requiresAuthorization;
        Level = level;
        Stackable = stackable;
        ReferenceLabel = string.IsNullOrWhiteSpace(referenceLabel) ? null : referenceLabel.Trim();
        ValidFrom = validFrom;
        ValidTo = validTo;
        LocationIds = (locationIds ?? []).Where(x => x != Guid.Empty).Distinct().ToList();
        ItemKinds = (itemKinds ?? []).Distinct().ToList();
        BillableItemIds = (billableItemIds ?? []).Where(x => x != Guid.Empty).Distinct().ToList();
        Active = active;
        UpdatedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
    }

    /// <summary>¿Vale para todas las sedes? Esos solo los mantiene quien tiene alcance de organización.</summary>
    public bool AllLocations => LocationIds.Count == 0;

    public bool IsInEffectOn(DateOnly day) =>
        Active
        && (ValidFrom is not { } desde || day >= desde)
        && (ValidTo is not { } hasta || day <= hasta);

    public bool AppliesToLocation(Guid locationId) => AllLocations || LocationIds.Contains(locationId);

    /// <summary>
    /// ¿Aplica a este cobrable? Sin filtros, a todos. Con filtros, basta con que coincida la clase
    /// o el cobrable puntual.
    /// </summary>
    public bool AppliesToItem(Guid billableItemId, BillableItemKind itemKind) =>
        (ItemKinds.Count == 0 && BillableItemIds.Count == 0)
        || ItemKinds.Contains(itemKind)
        || BillableItemIds.Contains(billableItemId);

    public bool AllowsLevel(DiscountLevel level) => Level == DiscountLevel.Both || Level == level;

    /// <summary>
    /// El valor que se aplica: el del catálogo si es fijo, o el que escribió el usuario si es
    /// abierto, sin pasar del máximo.
    /// </summary>
    /// <returns>El valor, o el motivo por el que no se acepta.</returns>
    public (decimal? Value, string? Rejected) ResolveValue(decimal? entered)
    {
        if (ValueMode == DiscountValueMode.Fixed)
        {
            return (Value!.Value, null);
        }
        if (entered is not { } v || v <= 0)
        {
            return (null, $"Escriba el valor del descuento «{Name}».");
        }
        if (Kind == DiscountKind.Percent && v > 100)
        {
            return (null, "Un porcentaje no puede pasar de 100.");
        }
        if (Value is { } maximo && v > maximo)
        {
            return (null, Kind == DiscountKind.Percent
                ? $"«{Name}» admite hasta {maximo:0.##} %."
                : $"«{Name}» admite hasta {maximo:N2}.");
        }
        return (v, null);
    }
}
