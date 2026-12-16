using System.Security.Claims;
using IMed.Api.Application.Authorization;
using IMed.Api.Application.Billing;
using IMed.Api.Domain.Authorization;
using IMed.Api.WebApi.Http;

namespace IMed.Api.WebApi.Endpoints;

/// <summary>
/// Descuentos: el catálogo de la organización y los descuentos aplicados a los cargos.
///
/// <para><b>Aplicar</b> lo hace quien cobra o captura cargos. <b>Autorizar</b> lo hace quien
/// tiene <c>billing.discounts.authorize</c>; si es el mismo que aplica, el descuento entra en
/// firme con él como autorizante. Quién autorizó lo decide siempre el servidor, nunca el
/// cliente.</para>
/// </summary>
public static class BillingDiscountEndpoints
{
    public static IEndpointRouteBuilder MapBillingDiscountEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/billing")
            .WithTags("Billing · Descuentos")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.BillingRead));

        group.MapGet("/discounts", ListAsync)
            .WithName("ListDiscounts")
            .WithSummary("Catálogo de descuentos. Editable dice si quien mira puede modificarlo.");

        group.MapPost("/discounts", CreateAsync)
            .WithName("CreateDiscount")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.BillingDiscountsManage));

        group.MapPut("/discounts/{discountId:guid}", UpdateAsync)
            .WithName("UpdateDiscount")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.BillingDiscountsManage));

        group.MapGet("/accounts/{accountId:guid}/discounts", ListAccountAsync)
            .WithName("ListAccountDiscounts")
            .WithSummary("Descuentos de la cuenta en cualquier estado: aplicados, por autorizar, rechazados, quitados.");

        group.MapPost("/charges/{chargeId:guid}/discounts", ApplyLineAsync)
            .WithName("ApplyLineDiscount")
            .WithSummary("Aplica un descuento del catálogo a una línea.")
            .RequireAuthorization(PermissionPolicy.ForAny(PermissionCatalog.BillingCollect, PermissionCatalog.BillingCharge));

        group.MapPost("/accounts/{accountId:guid}/discounts", ApplyInvoiceAsync)
            .WithName("ApplyInvoiceDiscount")
            .WithSummary("Aplica un descuento a la factura completa, repartido entre las líneas.")
            .RequireAuthorization(PermissionPolicy.ForAny(PermissionCatalog.BillingCollect, PermissionCatalog.BillingCharge));

        group.MapDelete("/charge-discounts/{id:guid}", RemoveAsync)
            .WithName("RemoveChargeDiscount")
            .WithSummary("Quita un descuento antes de facturar. Si es de factura, quita todas sus líneas.")
            .RequireAuthorization(PermissionPolicy.ForAny(PermissionCatalog.BillingCollect, PermissionCatalog.BillingCharge));

        group.MapGet("/charge-discounts/pending", ListPendingAsync)
            .WithName("ListPendingDiscounts")
            .WithSummary("Descuentos que esperan autorización, de las sedes donde quien pregunta autoriza.")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.BillingDiscountsAuthorize));

        group.MapPost("/charge-discounts/{id:guid}/approve", ApproveAsync)
            .WithName("ApproveChargeDiscount")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.BillingDiscountsAuthorize));

        group.MapPost("/charge-discounts/{id:guid}/reject", RejectAsync)
            .WithName("RejectChargeDiscount")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.BillingDiscountsAuthorize));

        return app;
    }

    // ── Catálogo ──

    private static Task<IResult> ListAsync(
        bool? activeOnly, ClaimsPrincipal principal, ListDiscountsHandler handler,
        LocationScopeResolver scopes, CancellationToken ct) =>
        Run(principal, async (org, _) =>
        {
            var alcance = await ScopeRun.ForAsync(principal, scopes, org, PermissionCatalog.BillingDiscountsManage, ct);
            return Results.Ok(await handler.HandleAsync(org, activeOnly ?? false, alcance, ct));
        });

    private static Task<IResult> CreateAsync(
        SaveDiscountRequest request, ClaimsPrincipal principal, SaveDiscountHandler handler,
        LocationScopeResolver scopes, CancellationToken ct) =>
        Run(principal, async (org, _) =>
        {
            var alcance = await ScopeRun.ForAsync(principal, scopes, org, PermissionCatalog.BillingDiscountsManage, ct);
            var dto = await handler.HandleAsync(request.ToCommand(org, null, alcance), ct);
            return Results.Created($"/api/billing/discounts/{dto.Id}", dto);
        });

    private static Task<IResult> UpdateAsync(
        Guid discountId, SaveDiscountRequest request, ClaimsPrincipal principal, SaveDiscountHandler handler,
        LocationScopeResolver scopes, CancellationToken ct) =>
        Run(principal, async (org, _) =>
        {
            var alcance = await ScopeRun.ForAsync(principal, scopes, org, PermissionCatalog.BillingDiscountsManage, ct);
            return Results.Ok(await handler.HandleAsync(request.ToCommand(org, discountId, alcance), ct));
        });

    // ── Aplicados ──

    private static Task<IResult> ListAccountAsync(
        Guid accountId, ClaimsPrincipal principal, ListAccountDiscountsHandler handler, CancellationToken ct) =>
        Run(principal, async (org, _) => Results.Ok(await handler.HandleAsync(org, accountId, ct)));

    private static Task<IResult> ApplyLineAsync(
        Guid chargeId, ApplyDiscountRequest request, ClaimsPrincipal principal, ApplyLineDiscountHandler handler,
        LocationScopeResolver scopes, CancellationToken ct) =>
        Run(principal, async (org, user) =>
        {
            var autoriza = await ScopeRun.ForAsync(principal, scopes, org, PermissionCatalog.BillingDiscountsAuthorize, ct);
            return Results.Ok(await handler.HandleAsync(new ApplyLineDiscountCommand(
                org, chargeId, request.DiscountId, request.Value, request.Reference, request.Note, user, autoriza), ct));
        });

    private static Task<IResult> ApplyInvoiceAsync(
        Guid accountId, ApplyDiscountRequest request, ClaimsPrincipal principal, ApplyInvoiceDiscountHandler handler,
        LocationScopeResolver scopes, CancellationToken ct) =>
        Run(principal, async (org, user) =>
        {
            var autoriza = await ScopeRun.ForAsync(principal, scopes, org, PermissionCatalog.BillingDiscountsAuthorize, ct);
            return Results.Ok(await handler.HandleAsync(new ApplyInvoiceDiscountCommand(
                org, accountId, request.DiscountId, request.Value, request.Reference, request.Note, user, autoriza,
                request.ChargeIds), ct));
        });

    private static Task<IResult> RemoveAsync(
        Guid id, ClaimsPrincipal principal, RemoveChargeDiscountHandler handler, CancellationToken ct) =>
        Run(principal, async (org, user) =>
        {
            await handler.HandleAsync(org, id, user, ct);
            return Results.NoContent();
        });

    private static Task<IResult> ListPendingAsync(
        ClaimsPrincipal principal, ListPendingDiscountsHandler handler, LocationScopeResolver scopes, CancellationToken ct) =>
        Run(principal, async (org, _) =>
        {
            var alcance = await ScopeRun.ForAsync(principal, scopes, org, PermissionCatalog.BillingDiscountsAuthorize, ct);
            return Results.Ok(await handler.HandleAsync(org, alcance, ct));
        });

    private static Task<IResult> ApproveAsync(
        Guid id, ClaimsPrincipal principal, DecideChargeDiscountHandler handler,
        LocationScopeResolver scopes, CancellationToken ct) =>
        Run(principal, async (org, user) =>
        {
            var alcance = await ScopeRun.ForAsync(principal, scopes, org, PermissionCatalog.BillingDiscountsAuthorize, ct);
            return Results.Ok(await handler.HandleAsync(org, id, user, approve: true, null, alcance, ct));
        });

    private static Task<IResult> RejectAsync(
        Guid id, RejectDiscountRequest request, ClaimsPrincipal principal, DecideChargeDiscountHandler handler,
        LocationScopeResolver scopes, CancellationToken ct) =>
        Run(principal, async (org, user) =>
        {
            var alcance = await ScopeRun.ForAsync(principal, scopes, org, PermissionCatalog.BillingDiscountsAuthorize, ct);
            return Results.Ok(await handler.HandleAsync(org, id, user, approve: false, request.Reason, alcance, ct));
        });

    /// <summary>Organización y usuario del token, y los errores de dominio a su código HTTP.</summary>
    private static async Task<IResult> Run(ClaimsPrincipal principal, Func<Guid, Guid, Task<IResult>> action)
    {
        if (!Guid.TryParse(principal.FindFirstValue("organization_id"), out var org))
        {
            return Results.Problem(
                title: "Sin organización", detail: "El token no trae organization_id.",
                statusCode: StatusCodes.Status403Forbidden);
        }
        var raw = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        if (!Guid.TryParse(raw, out var user))
        {
            return Results.Problem(
                title: "Sin usuario", detail: "El token no identifica al usuario.",
                statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            return await action(org, user);
        }
        catch (OutOfLocationScopeException ex)
        {
            return ScopeRun.OutOfScope(ex);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(title: "No existe", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Solicitud inválida", detail: ex.ParaUsuario(), statusCode: StatusCodes.Status400BadRequest);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(title: "No se pudo aplicar", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }
}

public sealed record SaveDiscountRequest(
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
    bool? Active)
{
    public SaveDiscountCommand ToCommand(Guid org, Guid? id, LocationScope scope) => new(
        org, id, Code, Name, Kind, ValueMode, Value, RequiresAuthorization, Level, Stackable, ReferenceLabel,
        ValidFrom, ValidTo, LocationIds, ItemKinds, BillableItemIds, Active ?? true, scope);
}

/// <param name="Value">Solo para un descuento abierto: el porcentaje o el monto que se aplica.</param>
/// <param name="ChargeIds">Solo para uno a la factura: las líneas que se van a facturar.</param>
public sealed record ApplyDiscountRequest(
    Guid DiscountId,
    decimal? Value,
    string? Reference,
    string? Note,
    IReadOnlyList<Guid>? ChargeIds);

public sealed record RejectDiscountRequest(string Reason);
