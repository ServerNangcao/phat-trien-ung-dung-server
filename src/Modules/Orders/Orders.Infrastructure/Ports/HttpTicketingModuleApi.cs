using System.Net.Http.Json;
using System.Text.Json;
using TContracts = Ticketing.Contracts;
using Ticketing.Modules.Orders.Application.Ports;
using Ticketing.SharedKernel;

namespace Ticketing.Modules.Orders.Infrastructure.Ports;

/// <summary>
/// HTTP adapter for the Ticketing module's public API (TV4). The routes below are the
/// consumer-driven contract Orders relies on; the Ticketing module owns their implementation.
/// This adapts Ticketing.Contracts types to the Application.Ports types.
/// </summary>
public sealed class HttpTicketingModuleApi : ITicketingModuleApi
{
    private readonly HttpClient _httpClient;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public HttpTicketingModuleApi(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<Result<ReservationDto>> GetReservationAsync(Guid reservationId, CancellationToken cancellationToken = default)
    {
        try
        {
            var reservation = await _httpClient.GetFromJsonAsync<TContracts.ReservationDto>(
                $"api/ticketing/reservations/{reservationId}", _jsonOptions, cancellationToken);

            if (reservation is null)
                return Result<ReservationDto>.Failure(Error.NotFound("Reservation not found."));

            // Map Ticketing.Contracts.ReservationDto to Application.Ports.ReservationDto
            // Note: The Ticketing.Contracts.ReservationDto has a flat structure with Quantity/UnitPrice
            // but the Application.Ports expects Items with ReservationItemDto
            var item = new ReservationItemDto(
                reservation.TicketTypeId,
                "Vé tiêu chuẩn", // Will be enriched by calling GetTypesAsync if needed
                reservation.Quantity,
                reservation.UnitPrice);

            var mapped = new ReservationDto(
                reservation.Id, // Id maps to ReservationId
                reservation.CustomerId,
                reservation.EventId,
                new[] { item },
                reservation.ExpiresAtUtc,
                string.Equals(reservation.Status, "Active", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reservation.Status, "PaymentPending", StringComparison.OrdinalIgnoreCase),
                ""); // CustomerEmail not in contract, will be enriched from JWT claim

            return Result<ReservationDto>.Success(mapped);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return Result<ReservationDto>.Failure(Error.Internal($"Ticketing module unreachable: {ex.Message}"));
        }
    }

    public async Task<Result<IReadOnlyList<TicketDto>>> GetTicketsByEventAsync(Guid eventId, CancellationToken cancellationToken = default)
    {
        try
        {
            var tickets = await _httpClient.GetFromJsonAsync<IReadOnlyList<TContracts.TicketDto>>(
                $"api/ticketing/events/{eventId}/tickets", _jsonOptions, cancellationToken);

            if (tickets is null || tickets.Count == 0)
                return Result<IReadOnlyList<TicketDto>>.Success(Array.Empty<TicketDto>());

            // Map Ticketing.Contracts.TicketDto to Application.Ports.TicketDto
            var mapped = tickets.Select(t => new TicketDto(
                t.Id,
                t.OrderId,
                t.CustomerId,
                t.TicketTypeId,
                t.TicketTypeName,
                t.Status,
                t.CreatedAt)).ToArray();

            return Result<IReadOnlyList<TicketDto>>.Success(mapped);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return Result<IReadOnlyList<TicketDto>>.Failure(Error.Internal($"Ticketing module unreachable: {ex.Message}"));
        }
    }

    public async Task<Result> CancelReservationAsync(Guid reservationId, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _httpClient.PutAsync(
                $"api/ticketing/reservations/{reservationId}/cancel", content: null, cancellationToken);

            return response.IsSuccessStatusCode
                ? Result.Success()
                : Result.Failure(Error.Internal($"Ticketing reservation cancel returned HTTP {(int)response.StatusCode}."));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return Result.Failure(Error.Internal($"Ticketing module unreachable: {ex.Message}"));
        }
    }
}