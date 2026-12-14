namespace IMed.Api.Domain.Billing.Discounts;

/// <summary>En qué quedó un descuento aplicado.</summary>
public enum ChargeDiscountStatus
{
    /// <summary>En firme: resta del importe de la línea.</summary>
    Applied = 0,

    /// <summary>Pide autorización y todavía nadie la dio. La línea no se factura mientras tanto.</summary>
    Pending = 1,

    /// <summary>Quien podía autorizarlo dijo que no.</summary>
    Rejected = 2,

    /// <summary>Se quitó antes de facturar.</summary>
    Removed = 3,
}

/// <summary>
/// Un descuento del catálogo aplicado a un cargo.
///
/// <para><b>Congela todo lo que explica el descuento.</b> Nombre, código, clase, valor y monto se
/// copian al aplicarlo, igual que el cargo congela su precio: cambiar o desactivar el descuento en
/// el catálogo no puede cambiar lo que ya se le descontó a alguien.</para>
///
/// <para><b>Deja rastro de todo.</b> Quién lo aplicó, quién lo autorizó o lo rechazó y quién lo
/// quitó. Uno rechazado o quitado no se borra: es parte de lo que el dueño audita.</para>
///
/// <para>Un descuento a la factura completa se guarda como un <see cref="ChargeDiscount"/> por
/// línea con el mismo <see cref="GroupId"/>: el impuesto se calcula por línea, así que el
/// descuento tiene que estar repartido en ellas. Se autoriza, se rechaza y se quita como uno solo.</para>
/// </summary>
public sealed class ChargeDiscount
{
    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid AccountId { get; private set; }
    public Guid ChargeId { get; private set; }
    public Guid DiscountId { get; private set; }

    /// <summary>Sede del cargo, para el alcance de quien autoriza y para los reportes.</summary>
    public Guid LocationId { get; private set; }

    public string DiscountCode { get; private set; } = string.Empty;

    /// <summary>Nombre congelado: es lo que sale en la factura.</summary>
    public string DiscountName { get; private set; } = string.Empty;

    public DiscountKind Kind { get; private set; }

    /// <summary>El porcentaje o el monto que se aplicó (para uno a la factura, el del total).</summary>
    public decimal Value { get; private set; }

    /// <summary>Lo que resta de esta línea.</summary>
    public decimal Amount { get; private set; }

    public DiscountLevel Level { get; private set; }

    /// <summary>Mismo valor en todas las líneas de un descuento a la factura. Null en uno por línea.</summary>
    public Guid? GroupId { get; private set; }

    /// <summary>Si el descuento la pide: número de carné, convenio…</summary>
    public string? Reference { get; private set; }

    /// <summary>Nota libre de quien lo aplicó.</summary>
    public string? Note { get; private set; }

    public bool Stackable { get; private set; }
    public bool RequiredAuthorization { get; private set; }

    public ChargeDiscountStatus Status { get; private set; }
    public Guid AppliedBy { get; private set; }
    public DateTimeOffset AppliedAt { get; private set; }
    public Guid? AuthorizedBy { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public Guid? RejectedBy { get; private set; }
    public DateTimeOffset? RejectedAt { get; private set; }
    public string? RejectionReason { get; private set; }
    public Guid? RemovedBy { get; private set; }
    public DateTimeOffset? RemovedAt { get; private set; }

    private ChargeDiscount() { }

    /// <param name="selfAuthorized">
    /// Quien lo aplica puede autorizar descuentos: queda registrado como quien lo autorizó y el
    /// descuento entra en firme. Así funcionan las clínicas pequeñas donde el cajero decide.
    /// </param>
    public static ChargeDiscount Apply(
        Guid organizationId,
        Guid accountId,
        Guid chargeId,
        Guid locationId,
        Discount discount,
        decimal value,
        decimal amount,
        DiscountLevel level,
        Guid appliedBy,
        bool selfAuthorized,
        Guid? groupId = null,
        string? reference = null,
        string? note = null,
        TimeProvider? timeProvider = null)
    {
        if (amount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "El descuento tiene que restar algo.");
        }
        if (level == DiscountLevel.Both)
        {
            throw new ArgumentException("Un descuento aplicado es de línea o de factura.", nameof(level));
        }
        if (discount.ReferenceLabel is { } etiqueta && string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException($"«{discount.Name}» pide {etiqueta}.", nameof(reference));
        }

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var enFirme = !discount.RequiresAuthorization || selfAuthorized;
        return new ChargeDiscount
        {
            Id = Guid.CreateVersion7(now),
            OrganizationId = organizationId,
            AccountId = accountId,
            ChargeId = chargeId,
            DiscountId = discount.Id,
            LocationId = locationId,
            DiscountCode = discount.Code,
            DiscountName = discount.Name,
            Kind = discount.Kind,
            Value = value,
            Amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero),
            Level = level,
            GroupId = groupId,
            Reference = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim(),
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            Stackable = discount.Stackable,
            RequiredAuthorization = discount.RequiresAuthorization,
            Status = enFirme ? ChargeDiscountStatus.Applied : ChargeDiscountStatus.Pending,
            AppliedBy = appliedBy,
            AppliedAt = now,
            AuthorizedBy = discount.RequiresAuthorization && selfAuthorized ? appliedBy : null,
            AuthorizedAt = discount.RequiresAuthorization && selfAuthorized ? now : null,
        };
    }

    /// <summary>¿Cuenta para el cargo? Los aplicados restan; los pendientes bloquean la factura.</summary>
    public bool IsLive => Status is ChargeDiscountStatus.Applied or ChargeDiscountStatus.Pending;

    public void Authorize(Guid by, TimeProvider? timeProvider = null)
    {
        if (Status != ChargeDiscountStatus.Pending)
        {
            throw new InvalidOperationException("Este descuento no está esperando autorización.");
        }
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        Status = ChargeDiscountStatus.Applied;
        AuthorizedBy = by;
        AuthorizedAt = now;
    }

    public void Reject(Guid by, string reason, TimeProvider? timeProvider = null)
    {
        if (Status != ChargeDiscountStatus.Pending)
        {
            throw new InvalidOperationException("Este descuento no está esperando autorización.");
        }
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Rechazar un descuento exige motivo.", nameof(reason));
        }
        Status = ChargeDiscountStatus.Rejected;
        RejectedBy = by;
        RejectedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
        RejectionReason = reason.Trim();
    }

    public void Remove(Guid by, TimeProvider? timeProvider = null)
    {
        if (!IsLive)
        {
            throw new InvalidOperationException("Este descuento ya no está aplicado.");
        }
        Status = ChargeDiscountStatus.Removed;
        RemovedBy = by;
        RemovedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
    }
}
