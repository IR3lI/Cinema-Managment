using System.Data;
using CineManagement.Data;
using CineManagement.DTOs;
using CineManagement.Hubs;
using CineManagement.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CineManagement.Modules.Ordering.Services;

public class BookingService : IBookingService
{
    public const int DefaultHoldMinutes = 7;

    private readonly ApplicationDbContext _db;
    private readonly IHubContext<SeatBookingHub> _hubContext;
    private readonly ILogger<BookingService> _logger;

    public BookingService(
        ApplicationDbContext db,
        IHubContext<SeatBookingHub> hubContext,
        ILogger<BookingService> logger)
    {
        _db = db;
        _hubContext = hubContext;
        _logger = logger;
    }

    public async Task<SeatMapDto> GetSeatMapAsync(
        int showtimeId,
        string? userId,
        CancellationToken cancellationToken = default)
    {
        var showtime = await _db.Showtimes
            .AsNoTracking()
            .Include(s => s.Movie)
            .Include(s => s.Room)
            .FirstOrDefaultAsync(s => s.ShowtimeId == showtimeId, cancellationToken);

        if (showtime?.Room == null || showtime.Movie == null)
            throw new InvalidOperationException("Suất chiếu không tồn tại.");

        var now = DateTime.UtcNow;

        // Query all ShowtimeSeats for this showtime with Seat and SeatType
        var showtimeSeats = await _db.ShowtimeSeats
            .AsNoTracking()
            .Include(ss => ss.Seat)
                .ThenInclude(s => s!.SeatType)
            .Where(ss => ss.ShowtimeId == showtimeId && ss.Seat != null && ss.Seat.IsActive)
            .ToListAsync(cancellationToken);

        // Active SeatTypes for UI legend
        var seatTypes = await _db.SeatTypes
            .AsNoTracking()
            .Where(st => st.IsActive)
            .OrderBy(st => st.SeatTypeId)
            .ToListAsync(cancellationToken);

        var legend = seatTypes.Select(st => new SeatTypeLegendDto
        {
            SeatTypeId = st.SeatTypeId,
            Code = st.Code,
            Name = st.Name,
            Surcharge = st.Surcharge,
            ColSpan = st.ColSpan,
            ColorCode = st.ColorCode,
            Description = st.Description
        }).ToList();

        DateTime? myHoldExpires = null;
        if (!string.IsNullOrEmpty(userId))
        {
            var myHolds = showtimeSeats
                .Where(ss => ss.HeldByUserId == userId
                          && ss.Status == ShowtimeSeatStatus.Held
                          && ss.HoldExpiresAt > now)
                .ToList();

            if (myHolds.Count > 0)
                myHoldExpires = myHolds.Max(ss => ss.HoldExpiresAt);
        }

        var allCells = showtimeSeats.Select(ss =>
        {
            var seat = ss.Seat!;
            var st = seat.SeatType;

            // Tự động coi các ghế đang Held nhưng HoldExpiresAt <= UtcNow là Available
            var effectiveStatus = ss.Status;
            if (effectiveStatus == ShowtimeSeatStatus.Held && ss.HoldExpiresAt <= now)
            {
                effectiveStatus = ShowtimeSeatStatus.Available;
            }

            var availabilityStatus = effectiveStatus switch
            {
                ShowtimeSeatStatus.Reserved => SeatAvailabilityStatus.Sold,
                ShowtimeSeatStatus.Held => SeatAvailabilityStatus.Held,
                _ => SeatAvailabilityStatus.Available
            };

            var isHeldByMe = availabilityStatus == SeatAvailabilityStatus.Held
                          && !string.IsNullOrEmpty(userId)
                          && ss.HeldByUserId == userId;

            var surcharge = st?.Surcharge ?? 0m;
            var price = showtime.TicketPrice + surcharge;

            return new SeatCellDto
            {
                ShowtimeSeatId = ss.ShowtimeSeatId,
                SeatId = ss.SeatId,
                SeatCode = $"{seat.RowLabel}{seat.SeatNumber}",
                RowLabel = seat.RowLabel,
                SeatNumber = seat.SeatNumber,
                GridRow = seat.GridRow,
                GridCol = seat.GridCol,
                ColSpan = st?.ColSpan ?? 1,
                ColorCode = st?.ColorCode ?? "#6c757d",
                SeatTypeId = seat.SeatTypeId,
                SeatTypeCode = st?.Code ?? "STANDARD",
                SeatTypeName = st?.Name ?? "Thường",
                SeatType = seat.SeatTypeLegacy,
                Status = availabilityStatus,
                IsHeldByCurrentUser = isHeldByMe,
                Price = price
            };
        })
        .OrderBy(c => c.GridRow)
        .ThenBy(c => c.GridCol)
        .ToList();

        var rows = allCells
            .GroupBy(c => c.RowLabel)
            .OrderBy(g => g.First().GridRow)
            .Select(g => new SeatRowDto
            {
                RowLabel = g.Key,
                GridRow = g.First().GridRow,
                Seats = g.ToList()
            })
            .ToList();

        var totalSeats = allCells.Count;
        var availableSeats = allCells.Count(c => c.Status == SeatAvailabilityStatus.Available);

        return new SeatMapDto
        {
            ShowtimeId = showtime.ShowtimeId,
            MovieId = showtime.MovieId,
            MovieTitle = showtime.Movie.Title,
            RoomId = showtime.RoomId,
            RoomName = showtime.Room.RoomName,
            TotalRows = showtime.Room.TotalRows,
            TotalCols = showtime.Room.TotalCols,
            StartTime = showtime.StartTime,
            BaseTicketPrice = showtime.TicketPrice,
            TotalSeats = totalSeats,
            AvailableSeats = availableSeats,
            MyHoldExpiresAt = myHoldExpires,
            SeatTypes = legend,
            Rows = rows,
            AllSeats = allCells
        };
    }

    public async Task<HoldSeatResponseDto> HoldSeatAsync(
        string userId,
        HoldSeatRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var seatIds = request.SeatIds.Distinct().ToList();
        if (seatIds.Count == 0)
        {
            return new HoldSeatResponseDto
            {
                Success = false,
                Message = "Vui lòng chọn ít nhất một ghế."
            };
        }

        var holdMinutes = request.HoldMinutes > 0 ? request.HoldMinutes : DefaultHoldMinutes;
        var now = DateTime.UtcNow;
        var expiresAt = now.AddMinutes(holdMinutes);

        using var transaction = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        try
        {
            var showtime = await _db.Showtimes
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.ShowtimeId == request.ShowtimeId, cancellationToken);

            if (showtime == null || showtime.Status != ShowtimeStatus.Available)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new HoldSeatResponseDto
                {
                    Success = false,
                    Message = "Suất chiếu không khả dụng."
                };
            }

            // Truy vấn trực tiếp ShowtimeSeats cần giữ (có ConcurrencyCheck Version)
            var targetSeats = await _db.ShowtimeSeats
                .Include(ss => ss.Seat)
                .Where(ss => ss.ShowtimeId == request.ShowtimeId && seatIds.Contains(ss.SeatId))
                .ToListAsync(cancellationToken);

            if (targetSeats.Count != seatIds.Count)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new HoldSeatResponseDto
                {
                    Success = false,
                    Message = "Một số ghế không tồn tại trong suất chiếu này."
                };
            }

            var conflictSeats = new List<string>();
            var conflictSeatIds = new List<int>();

            foreach (var ss in targetSeats)
            {
                // Nếu đã bán
                if (ss.Status == ShowtimeSeatStatus.Reserved)
                {
                    var code = ss.Seat != null ? $"{ss.Seat.RowLabel}{ss.Seat.SeatNumber}" : $"#{ss.SeatId}";
                    conflictSeats.Add(code);
                    conflictSeatIds.Add(ss.SeatId);
                }
                // Nếu đang bị người khác giữ còn hạn
                else if (ss.Status == ShowtimeSeatStatus.Held && ss.HeldByUserId != userId && ss.HoldExpiresAt > now)
                {
                    var code = ss.Seat != null ? $"{ss.Seat.RowLabel}{ss.Seat.SeatNumber}" : $"#{ss.SeatId}";
                    conflictSeats.Add(code);
                    conflictSeatIds.Add(ss.SeatId);
                }
            }

            if (conflictSeats.Count > 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new HoldSeatResponseDto
                {
                    Success = false,
                    Message = $"Ghế {string.Join(", ", conflictSeats)} đang được người khác giữ hoặc đã đặt.",
                    ConflictSeatIds = conflictSeatIds
                };
            }

            // Giải phóng các ghế trước đó user đang giữ ở suất này mà không nằm trong request mới
            var previousHolds = await _db.ShowtimeSeats
                .Include(ss => ss.Seat)
                .Where(ss => ss.ShowtimeId == request.ShowtimeId
                          && ss.HeldByUserId == userId
                          && ss.Status == ShowtimeSeatStatus.Held
                          && !seatIds.Contains(ss.SeatId))
                .ToListAsync(cancellationToken);

            foreach (var prev in previousHolds)
            {
                prev.Status = ShowtimeSeatStatus.Available;
                prev.HeldByUserId = null;
                prev.HoldExpiresAt = null;
                prev.Version++;
                prev.UpdatedAt = now;
            }

            // Cập nhật trạng thái giữ ghế mới
            foreach (var ss in targetSeats)
            {
                ss.Status = ShowtimeSeatStatus.Held;
                ss.HeldByUserId = userId;
                ss.HoldExpiresAt = expiresAt;
                ss.Version++;
                ss.UpdatedAt = now;
            }

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            // Broadcast SignalR thời gian thực cho các client đang mở cùng suất chiếu
            try
            {
                var groupName = SeatBookingHub.GetShowtimeGroup(request.ShowtimeId);
                foreach (var prev in previousHolds)
                {
                    await _hubContext.Clients.Group(groupName).SendAsync("SeatStatusChanged", new
                    {
                        showtimeId = request.ShowtimeId,
                        seatId = prev.SeatId,
                        seatCode = prev.Seat?.SeatCode ?? $"#{prev.SeatId}",
                        status = "Available",
                        heldByUserId = (string?)null
                    }, cancellationToken);
                }

                foreach (var ss in targetSeats)
                {
                    await _hubContext.Clients.Group(groupName).SendAsync("SeatStatusChanged", new
                    {
                        showtimeId = request.ShowtimeId,
                        seatId = ss.SeatId,
                        seatCode = ss.Seat?.SeatCode ?? $"#{ss.SeatId}",
                        status = "Held",
                        heldByUserId = userId
                    }, cancellationToken);
                }
            }
            catch (Exception hubEx)
            {
                _logger.LogWarning(hubEx, "Không thể phát SignalR khi giữ ghế suất {ShowtimeId}", request.ShowtimeId);
            }

            return new HoldSeatResponseDto
            {
                Success = true,
                Message = $"Đã giữ {seatIds.Count} ghế trong {holdMinutes} phút.",
                ExpiresAt = expiresAt,
                HeldSeatIds = seatIds
            };
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogWarning(ex, "DbUpdateConcurrencyException khi giữ ghế suất {ShowtimeId}", request.ShowtimeId);
            return new HoldSeatResponseDto
            {
                Success = false,
                Message = "Ghế vừa được người khác giữ. Vui lòng chọn ghế khác.",
                ConflictSeatIds = seatIds
            };
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogError(ex, "Lỗi giữ ghế suất {ShowtimeId}", request.ShowtimeId);
            throw;
        }
    }

    public async Task<bool> ReleaseSeatAsync(
        string userId,
        int showtimeId,
        List<int>? seatIds = null,
        CancellationToken cancellationToken = default)
    {
        var query = _db.ShowtimeSeats
            .Include(ss => ss.Seat)
            .Where(ss => ss.ShowtimeId == showtimeId
                      && ss.HeldByUserId == userId
                      && ss.Status == ShowtimeSeatStatus.Held);

        if (seatIds != null && seatIds.Count > 0)
        {
            query = query.Where(ss => seatIds.Contains(ss.SeatId));
        }

        var seats = await query.ToListAsync(cancellationToken);
        if (seats.Count == 0) return true;

        var now = DateTime.UtcNow;
        foreach (var ss in seats)
        {
            ss.Status = ShowtimeSeatStatus.Available;
            ss.HeldByUserId = null;
            ss.HoldExpiresAt = null;
            ss.Version++;
            ss.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(cancellationToken);

        try
        {
            var groupName = SeatBookingHub.GetShowtimeGroup(showtimeId);
            foreach (var ss in seats)
            {
                await _hubContext.Clients.Group(groupName).SendAsync("SeatStatusChanged", new
                {
                    showtimeId,
                    seatId = ss.SeatId,
                    seatCode = ss.Seat?.SeatCode ?? $"#{ss.SeatId}",
                    status = "Available",
                    heldByUserId = (string?)null
                }, cancellationToken);
            }
        }
        catch (Exception hubEx)
        {
            _logger.LogWarning(hubEx, "Không thể phát SignalR khi nhả ghế suất {ShowtimeId}", showtimeId);
        }

        return true;
    }

    public async Task<BookingResponseDto> CalculateTotalAmountAsync(
        BookingRequestDto request,
        string? userId = null,
        CancellationToken cancellationToken = default)
    {
        var quote = await BuildQuoteAsync(request, userId, persistVoucherCheck: false, cancellationToken);
        return MapQuoteToResponse(quote, booking: null, holdExpiresAt: null);
    }

    public async Task<BookingResponseDto> CreateBookingAsync(
        string userId,
        BookingRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var seatIds = request.SeatIds.Distinct().ToList();
        if (seatIds.Count == 0)
            throw new InvalidOperationException("Vui lòng chọn ít nhất một ghế.");

        using var transaction = await _db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        try
        {
            var now = DateTime.UtcNow;

            // Kiểm tra các ghế phải đang được user giữ hợp lệ trên ShowtimeSeats
            var showtimeSeats = await _db.ShowtimeSeats
                .Include(ss => ss.Seat)
                    .ThenInclude(s => s!.SeatType)
                .Where(ss => ss.ShowtimeId == request.ShowtimeId && seatIds.Contains(ss.SeatId))
                .ToListAsync(cancellationToken);

            if (showtimeSeats.Count != seatIds.Count)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new InvalidOperationException("Một hoặc nhiều ghế không hợp lệ.");
            }

            var invalidSeats = showtimeSeats
                .Where(ss => ss.Status != ShowtimeSeatStatus.Held
                          || ss.HeldByUserId != userId
                          || ss.HoldExpiresAt <= now)
                .ToList();

            if (invalidSeats.Count > 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new InvalidOperationException("Ghế chưa được giữ hoặc thời gian giữ chỗ đã hết. Vui lòng chọn lại ghế.");
            }

            var quote = await BuildQuoteAsync(request, userId, persistVoucherCheck: true, cancellationToken);

            var booking = new Booking
            {
                UserId = userId,
                ShowtimeId = request.ShowtimeId,
                VoucherId = quote.Voucher?.VoucherId,
                BookingCode = await GenerateUniqueBookingCodeAsync(cancellationToken),
                BookingTime = now,
                TicketAmount = quote.TicketAmount,
                FnBAmount = quote.FnBAmount,
                TotalAmount = quote.TotalAmount,
                DiscountAmount = quote.DiscountAmount,
                FinalAmount = quote.FinalAmount,
                Status = BookingStatus.Pending,
                PaymentStatus = PaymentStatus.Unpaid,
                PaymentMethod = request.PaymentMethod,
                PaymentReference = $"PAY-{Guid.NewGuid():N}"[..20],
                PaidAt = null,
                ContactEmail = request.ContactEmail,
                ContactPhone = request.ContactPhone,
                CreatedAt = now
            };

            _db.Bookings.Add(booking);
            await _db.SaveChangesAsync(cancellationToken);

            // 1. Tạo Tickets với ShowtimeSeatId (Status = Held khi chưa thanh toán)
            var seatLookup = showtimeSeats.ToDictionary(ss => ss.SeatId);
            foreach (var line in quote.TicketLines)
            {
                var ss = seatLookup[line.SeatId];
                var ticketCode = GenerateTicketCode();
                _db.Tickets.Add(new Ticket
                {
                    BookingId = booking.BookingId,
                    ShowtimeId = request.ShowtimeId,
                    SeatId = line.SeatId,
                    ShowtimeSeatId = ss.ShowtimeSeatId,
                    TicketCode = ticketCode,
                    SeatCode = line.SeatCode,
                    UnitPrice = line.UnitPrice,
                    Status = TicketStatus.Held,
                    QrPayload = ticketCode,
                    CreatedAt = now
                });
            }

            // 2. Tạo BookingConcessions
            foreach (var line in quote.FnBLines)
            {
                _db.BookingConcessions.Add(new BookingConcession
                {
                    BookingId = booking.BookingId,
                    FoodItemId = line.FoodItemId,
                    Quantity = line.Quantity,
                    UnitPrice = line.UnitPrice,
                    ItemName = line.ItemName,
                    CreatedAt = now
                });
            }

            // 3. Gia hạn trạng thái Held trên ShowtimeSeats trong 10 phút chờ thanh toán (tăng Version)
            var holdExpiresAt = now.AddMinutes(10);
            foreach (var ss in showtimeSeats)
            {
                ss.Status = ShowtimeSeatStatus.Held;
                ss.HeldByUserId = userId;
                ss.HoldExpiresAt = holdExpiresAt;
                ss.Version++;
                ss.UpdatedAt = now;
            }

            // 4. Tạo bản ghi Payment chuẩn ở trạng thái Unpaid (chờ thanh toán VietQR)
            _db.Payments.Add(new Payment
            {
                BookingId = booking.BookingId,
                Amount = booking.FinalAmount,
                Method = request.PaymentMethod,
                Provider = PaymentProvider.VietQR,
                TransactionCode = booking.PaymentReference,
                Status = PaymentStatus.Unpaid,
                PaidAt = null,
                CreatedAt = now
            });

            // 5. Cập nhật lượt dùng Voucher nếu có
            if (quote.Voucher != null)
            {
                var voucher = await _db.Vouchers
                    .FirstAsync(v => v.VoucherId == quote.Voucher.VoucherId, cancellationToken);

                if (voucher.UsageLimit.HasValue && voucher.UsedCount >= voucher.UsageLimit.Value)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    throw new InvalidOperationException("Mã giảm giá vừa hết lượt sử dụng.");
                }

                voucher.UsedCount++;
                voucher.UpdatedAt = now;
            }

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            booking.Tickets = await _db.Tickets
                .Where(t => t.BookingId == booking.BookingId)
                .ToListAsync(cancellationToken);
            booking.BookingConcessions = await _db.BookingConcessions
                .Where(o => o.BookingId == booking.BookingId)
                .ToListAsync(cancellationToken);
            booking.Voucher = quote.Voucher;

            return MapQuoteToResponse(quote, booking, holdExpiresAt: holdExpiresAt);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogWarning(ex, "DbUpdateConcurrencyException khi tạo booking suất {ShowtimeId}", request.ShowtimeId);
            throw new InvalidOperationException("Ghế vừa được người khác đặt hoặc đã thay đổi trạng thái. Vui lòng chọn lại.");
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task<Quote> BuildQuoteAsync(
        BookingRequestDto request,
        string? userId,
        bool persistVoucherCheck,
        CancellationToken cancellationToken)
    {
        var seatIds = request.SeatIds.Distinct().ToList();

        var showtime = await _db.Showtimes
            .AsNoTracking()
            .Include(s => s.Room)
            .FirstOrDefaultAsync(s => s.ShowtimeId == request.ShowtimeId, cancellationToken);

        if (showtime?.Room == null)
            throw new InvalidOperationException("Suất chiếu không tồn tại.");

        var showtimeSeats = await _db.ShowtimeSeats
            .AsNoTracking()
            .Include(ss => ss.Seat)
                .ThenInclude(s => s!.SeatType)
            .Where(ss => ss.ShowtimeId == request.ShowtimeId && seatIds.Contains(ss.SeatId))
            .ToListAsync(cancellationToken);

        if (showtimeSeats.Count != seatIds.Count)
            throw new InvalidOperationException("Một hoặc nhiều ghế không hợp lệ.");

        var ticketLines = showtimeSeats
            .OrderBy(ss => ss.Seat!.RowLabel)
            .ThenBy(ss => ss.Seat!.SeatNumber)
            .Select(ss =>
            {
                var seat = ss.Seat!;
                var surcharge = seat.SeatType?.Surcharge ?? 0m;
                var unitPrice = showtime.TicketPrice + surcharge;

                return new BookingTicketLineDto
                {
                    SeatId = ss.SeatId,
                    SeatCode = $"{seat.RowLabel}{seat.SeatNumber}",
                    UnitPrice = unitPrice,
                    Status = TicketStatus.Held
                };
            })
            .ToList();

        var ticketAmount = ticketLines.Sum(t => t.UnitPrice);

        var fnbLines = new List<BookingFnBLineDto>();
        foreach (var item in request.FnBItems.Where(x => x.Quantity > 0))
        {
            var food = await _db.FoodItems
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.FoodItemId == item.FoodItemId && f.IsAvailable, cancellationToken);

            if (food == null)
                throw new InvalidOperationException($"Món F&B #{item.FoodItemId} không còn phục vụ.");

            fnbLines.Add(new BookingFnBLineDto
            {
                FoodItemId = food.FoodItemId,
                ItemName = food.Name,
                Quantity = item.Quantity,
                UnitPrice = food.Price,
                SubTotal = food.Price * item.Quantity
            });
        }

        var fnbAmount = fnbLines.Sum(x => x.SubTotal);
        var total = ticketAmount + fnbAmount;

        var voucherResult = await TryApplyVoucherAsync(
            request.VoucherCode,
            total,
            userId,
            persistVoucherCheck,
            cancellationToken);

        var discount = voucherResult.Discount;
        var finalAmount = Math.Max(0, total - discount);

        return new Quote
        {
            ShowtimeId = request.ShowtimeId,
            PaymentMethod = request.PaymentMethod,
            TicketAmount = ticketAmount,
            FnBAmount = fnbAmount,
            TotalAmount = total,
            DiscountAmount = discount,
            FinalAmount = finalAmount,
            Voucher = voucherResult.Voucher,
            VoucherCode = voucherResult.Code,
            VoucherMessage = voucherResult.Message,
            VoucherApplied = voucherResult.Applied,
            TicketLines = ticketLines,
            FnBLines = fnbLines
        };
    }

    private async Task<(Voucher? Voucher, string? Code, string? Message, bool Applied, decimal Discount)> TryApplyVoucherAsync(
        string? code,
        decimal subtotal,
        string? userId,
        bool strictUsage,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code))
            return (null, null, null, false, 0);

        var normalized = code.Trim().ToUpperInvariant();
        var now = DateTime.UtcNow;

        var voucher = await _db.Vouchers
            .FirstOrDefaultAsync(v => v.Code == normalized, cancellationToken);

        if (voucher == null || !voucher.IsActive)
            return (null, normalized, "Mã giảm giá không hợp lệ hoặc đã hết hạn.", false, 0);

        if (voucher.ValidFrom > now || voucher.ValidTo.Date < now.Date)
            return (null, normalized, "Mã giảm giá không hợp lệ hoặc đã hết hạn.", false, 0);

        if (voucher.UsageLimit.HasValue && voucher.UsedCount >= voucher.UsageLimit.Value)
            return (null, normalized, "Mã giảm giá đã được sử dụng hết.", false, 0);

        if (voucher.MinOrderAmount > 0 && subtotal < voucher.MinOrderAmount)
        {
            return (null, normalized,
                $"Đơn tối thiểu {voucher.MinOrderAmount:N0} VNĐ để dùng mã này.",
                false, 0);
        }

        if (!string.IsNullOrEmpty(userId) && voucher.PerUserLimit > 0)
        {
            var usedByUser = await _db.Bookings.CountAsync(
                b => b.UserId == userId
                  && b.VoucherId == voucher.VoucherId
                  && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.Pending),
                cancellationToken);

            if (usedByUser >= voucher.PerUserLimit)
                return (null, normalized, "Bạn đã dùng hết lượt cho mã này.", false, 0);
        }

        decimal discount;
        if (voucher.DiscountType == DiscountType.FixedAmount)
            discount = voucher.DiscountAmount;
        else
            discount = Math.Round(subtotal * voucher.DiscountPercent / 100, 0, MidpointRounding.AwayFromZero);

        if (voucher.MaxDiscountAmount.HasValue)
            discount = Math.Min(discount, voucher.MaxDiscountAmount.Value);

        discount = Math.Min(discount, subtotal);

        _ = strictUsage;
        return (voucher, voucher.Code, $"Áp dụng thành công! Giảm {discount:N0} VNĐ", true, discount);
    }

    private static BookingResponseDto MapQuoteToResponse(Quote quote, Booking? booking, DateTime? holdExpiresAt)
    {
        var tickets = booking?.Tickets.Count > 0
            ? booking.Tickets.Select(t => new BookingTicketLineDto
            {
                TicketId = t.TicketId,
                TicketCode = t.TicketCode,
                SeatId = t.SeatId,
                SeatCode = t.SeatCode,
                UnitPrice = t.UnitPrice,
                Status = t.Status
            }).ToList()
            : quote.TicketLines;

        var fnb = booking?.BookingConcessions.Count > 0
            ? booking.BookingConcessions.Select(o => new BookingFnBLineDto
            {
                FoodItemId = o.FoodItemId,
                ItemName = o.ItemName ?? string.Empty,
                Quantity = o.Quantity,
                UnitPrice = o.UnitPrice,
                SubTotal = o.UnitPrice * o.Quantity
            }).ToList()
            : quote.FnBLines;

        return new BookingResponseDto
        {
            BookingId = booking?.BookingId ?? 0,
            BookingCode = booking?.BookingCode ?? string.Empty,
            ShowtimeId = quote.ShowtimeId,
            Status = booking?.Status ?? BookingStatus.Pending,
            PaymentStatus = booking?.PaymentStatus ?? PaymentStatus.Unpaid,
            PaymentMethod = booking?.PaymentMethod ?? quote.PaymentMethod,
            TicketAmount = quote.TicketAmount,
            FnBAmount = quote.FnBAmount,
            TotalAmount = quote.TotalAmount,
            DiscountAmount = quote.DiscountAmount,
            FinalAmount = quote.FinalAmount,
            VoucherCode = quote.VoucherCode,
            VoucherMessage = quote.VoucherMessage,
            VoucherApplied = quote.VoucherApplied,
            HoldExpiresAt = holdExpiresAt,
            PaidAt = booking?.PaidAt,
            Tickets = tickets,
            FnBItems = fnb
        };
    }

    private async Task<string> GenerateUniqueBookingCodeAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < 8; i++)
        {
            var code = "BK" + DateTime.UtcNow.ToString("yyMMdd") + Random.Shared.Next(1000, 9999);
            var exists = await _db.Bookings.AnyAsync(b => b.BookingCode == code, cancellationToken);
            if (!exists)
                return code;
        }

        return "BK" + DateTime.UtcNow.ToString("yyMMddHHmmss") + Random.Shared.Next(10, 99);
    }

    private static string GenerateTicketCode()
        => "TCK" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

    private sealed class Quote
    {
        public int ShowtimeId { get; init; }
        public PaymentMethod PaymentMethod { get; init; }
        public decimal TicketAmount { get; init; }
        public decimal FnBAmount { get; init; }
        public decimal TotalAmount { get; init; }
        public decimal DiscountAmount { get; init; }
        public decimal FinalAmount { get; init; }
        public Voucher? Voucher { get; init; }
        public string? VoucherCode { get; init; }
        public string? VoucherMessage { get; init; }
        public bool VoucherApplied { get; init; }
        public List<BookingTicketLineDto> TicketLines { get; init; } = [];
        public List<BookingFnBLineDto> FnBLines { get; init; } = [];
    }
}



// [v1-legacy-stub-001] Pending modular monolith refactor cleanup
// [v1-legacy-stub-002] Pending modular monolith refactor cleanup
// [v1-legacy-stub-003] Pending modular monolith refactor cleanup
// [v1-legacy-stub-004] Pending modular monolith refactor cleanup
// [v1-legacy-stub-005] Pending modular monolith refactor cleanup
// [v1-legacy-stub-006] Pending modular monolith refactor cleanup
// [v1-legacy-stub-007] Pending modular monolith refactor cleanup
// [v1-legacy-stub-008] Pending modular monolith refactor cleanup
// [v1-legacy-stub-009] Pending modular monolith refactor cleanup
// [v1-legacy-stub-010] Pending modular monolith refactor cleanup
// [v1-legacy-stub-011] Pending modular monolith refactor cleanup
// [v1-legacy-stub-012] Pending modular monolith refactor cleanup
// [v1-legacy-stub-013] Pending modular monolith refactor cleanup
// [v1-legacy-stub-014] Pending modular monolith refactor cleanup
// [v1-legacy-stub-015] Pending modular monolith refactor cleanup
// [v1-legacy-stub-016] Pending modular monolith refactor cleanup
// [v1-legacy-stub-017] Pending modular monolith refactor cleanup
// [v1-legacy-stub-018] Pending modular monolith refactor cleanup
// [v1-legacy-stub-019] Pending modular monolith refactor cleanup
// [v1-legacy-stub-020] Pending modular monolith refactor cleanup
// [v1-legacy-stub-021] Pending modular monolith refactor cleanup
// [v1-legacy-stub-022] Pending modular monolith refactor cleanup
// [v1-legacy-stub-023] Pending modular monolith refactor cleanup
// [v1-legacy-stub-024] Pending modular monolith refactor cleanup
// [v1-legacy-stub-025] Pending modular monolith refactor cleanup
// [v1-legacy-stub-026] Pending modular monolith refactor cleanup
// [v1-legacy-stub-027] Pending modular monolith refactor cleanup
// [v1-legacy-stub-028] Pending modular monolith refactor cleanup
// [v1-legacy-stub-029] Pending modular monolith refactor cleanup
// [v1-legacy-stub-030] Pending modular monolith refactor cleanup
// [v1-legacy-stub-031] Pending modular monolith refactor cleanup
// [v1-legacy-stub-032] Pending modular monolith refactor cleanup
// [v1-legacy-stub-033] Pending modular monolith refactor cleanup
// [v1-legacy-stub-034] Pending modular monolith refactor cleanup
// [v1-legacy-stub-035] Pending modular monolith refactor cleanup
// [v1-legacy-stub-036] Pending modular monolith refactor cleanup
// [v1-legacy-stub-037] Pending modular monolith refactor cleanup
// [v1-legacy-stub-038] Pending modular monolith refactor cleanup
// [v1-legacy-stub-039] Pending modular monolith refactor cleanup
// [v1-legacy-stub-040] Pending modular monolith refactor cleanup
// [v1-legacy-stub-041] Pending modular monolith refactor cleanup
// [v1-legacy-stub-042] Pending modular monolith refactor cleanup
// [v1-legacy-stub-043] Pending modular monolith refactor cleanup
// [v1-legacy-stub-044] Pending modular monolith refactor cleanup
// [v1-legacy-stub-045] Pending modular monolith refactor cleanup
// [v1-legacy-stub-046] Pending modular monolith refactor cleanup
// [v1-legacy-stub-047] Pending modular monolith refactor cleanup
// [v1-legacy-stub-048] Pending modular monolith refactor cleanup
// [v1-legacy-stub-049] Pending modular monolith refactor cleanup
// [v1-legacy-stub-050] Pending modular monolith refactor cleanup
// [v1-legacy-stub-051] Pending modular monolith refactor cleanup
// [v1-legacy-stub-052] Pending modular monolith refactor cleanup
// [v1-legacy-stub-053] Pending modular monolith refactor cleanup
// [v1-legacy-stub-054] Pending modular monolith refactor cleanup
// [v1-legacy-stub-055] Pending modular monolith refactor cleanup
// [v1-legacy-stub-056] Pending modular monolith refactor cleanup
// [v1-legacy-stub-057] Pending modular monolith refactor cleanup
// [v1-legacy-stub-058] Pending modular monolith refactor cleanup
// [v1-legacy-stub-059] Pending modular monolith refactor cleanup
// [v1-legacy-stub-060] Pending modular monolith refactor cleanup
// [v1-legacy-stub-061] Pending modular monolith refactor cleanup
// [v1-legacy-stub-062] Pending modular monolith refactor cleanup
// [v1-legacy-stub-063] Pending modular monolith refactor cleanup
// [v1-legacy-stub-064] Pending modular monolith refactor cleanup
// [v1-legacy-stub-065] Pending modular monolith refactor cleanup
// [v1-legacy-stub-066] Pending modular monolith refactor cleanup
// [v1-legacy-stub-067] Pending modular monolith refactor cleanup
// [v1-legacy-stub-068] Pending modular monolith refactor cleanup
// [v1-legacy-stub-069] Pending modular monolith refactor cleanup
// [v1-legacy-stub-070] Pending modular monolith refactor cleanup
// [v1-legacy-stub-071] Pending modular monolith refactor cleanup
// [v1-legacy-stub-072] Pending modular monolith refactor cleanup
// [v1-legacy-stub-073] Pending modular monolith refactor cleanup
// [v1-legacy-stub-074] Pending modular monolith refactor cleanup
// [v1-legacy-stub-075] Pending modular monolith refactor cleanup
// [v1-legacy-stub-076] Pending modular monolith refactor cleanup
// [v1-legacy-stub-077] Pending modular monolith refactor cleanup
// [v1-legacy-stub-078] Pending modular monolith refactor cleanup
// [v1-legacy-stub-079] Pending modular monolith refactor cleanup
// [v1-legacy-stub-080] Pending modular monolith refactor cleanup
// [v1-legacy-stub-081] Pending modular monolith refactor cleanup
// [v1-legacy-stub-082] Pending modular monolith refactor cleanup
// [v1-legacy-stub-083] Pending modular monolith refactor cleanup
// [v1-legacy-stub-084] Pending modular monolith refactor cleanup
// [v1-legacy-stub-085] Pending modular monolith refactor cleanup
// [v1-legacy-stub-086] Pending modular monolith refactor cleanup
// [v1-legacy-stub-087] Pending modular monolith refactor cleanup
// [v1-legacy-stub-088] Pending modular monolith refactor cleanup
// [v1-legacy-stub-089] Pending modular monolith refactor cleanup
// [v1-legacy-stub-090] Pending modular monolith refactor cleanup
// [v1-legacy-stub-091] Pending modular monolith refactor cleanup
// [v1-legacy-stub-092] Pending modular monolith refactor cleanup
// [v1-legacy-stub-093] Pending modular monolith refactor cleanup
// [v1-legacy-stub-094] Pending modular monolith refactor cleanup
// [v1-legacy-stub-095] Pending modular monolith refactor cleanup
// [v1-legacy-stub-096] Pending modular monolith refactor cleanup
// [v1-legacy-stub-097] Pending modular monolith refactor cleanup
// [v1-legacy-stub-098] Pending modular monolith refactor cleanup
// [v1-legacy-stub-099] Pending modular monolith refactor cleanup
// [v1-legacy-stub-100] Pending modular monolith refactor cleanup
// [v1-legacy-stub-101] Pending modular monolith refactor cleanup
// [v1-legacy-stub-102] Pending modular monolith refactor cleanup
// [v1-legacy-stub-103] Pending modular monolith refactor cleanup
// [v1-legacy-stub-104] Pending modular monolith refactor cleanup
// [v1-legacy-stub-105] Pending modular monolith refactor cleanup
// [v1-legacy-stub-106] Pending modular monolith refactor cleanup
// [v1-legacy-stub-107] Pending modular monolith refactor cleanup
// [v1-legacy-stub-108] Pending modular monolith refactor cleanup
// [v1-legacy-stub-109] Pending modular monolith refactor cleanup
// [v1-legacy-stub-110] Pending modular monolith refactor cleanup
// [v1-legacy-stub-111] Pending modular monolith refactor cleanup
// [v1-legacy-stub-112] Pending modular monolith refactor cleanup
// [v1-legacy-stub-113] Pending modular monolith refactor cleanup
// [v1-legacy-stub-114] Pending modular monolith refactor cleanup
// [v1-legacy-stub-115] Pending modular monolith refactor cleanup
// [v1-legacy-stub-116] Pending modular monolith refactor cleanup
// [v1-legacy-stub-117] Pending modular monolith refactor cleanup
// [v1-legacy-stub-118] Pending modular monolith refactor cleanup
// [v1-legacy-stub-119] Pending modular monolith refactor cleanup
// [v1-legacy-stub-120] Pending modular monolith refactor cleanup
// [v1-legacy-stub-121] Pending modular monolith refactor cleanup
// [v1-legacy-stub-122] Pending modular monolith refactor cleanup
// [v1-legacy-stub-123] Pending modular monolith refactor cleanup
// [v1-legacy-stub-124] Pending modular monolith refactor cleanup
// [v1-legacy-stub-125] Pending modular monolith refactor cleanup
// [v1-legacy-stub-126] Pending modular monolith refactor cleanup
// [v1-legacy-stub-127] Pending modular monolith refactor cleanup
// [v1-legacy-stub-128] Pending modular monolith refactor cleanup
// [v1-legacy-stub-129] Pending modular monolith refactor cleanup
// [v1-legacy-stub-130] Pending modular monolith refactor cleanup
// [v1-legacy-stub-131] Pending modular monolith refactor cleanup
// [v1-legacy-stub-132] Pending modular monolith refactor cleanup
// [v1-legacy-stub-133] Pending modular monolith refactor cleanup
// [v1-legacy-stub-134] Pending modular monolith refactor cleanup
// [v1-legacy-stub-135] Pending modular monolith refactor cleanup
// [v1-legacy-stub-136] Pending modular monolith refactor cleanup
// [v1-legacy-stub-137] Pending modular monolith refactor cleanup
// [v1-legacy-stub-138] Pending modular monolith refactor cleanup
// [v1-legacy-stub-139] Pending modular monolith refactor cleanup
// [v1-legacy-stub-140] Pending modular monolith refactor cleanup
// [v1-legacy-stub-141] Pending modular monolith refactor cleanup
// [v1-legacy-stub-142] Pending modular monolith refactor cleanup
// [v1-legacy-stub-143] Pending modular monolith refactor cleanup
// [v1-legacy-stub-144] Pending modular monolith refactor cleanup
// [v1-legacy-stub-145] Pending modular monolith refactor cleanup
// [v1-legacy-stub-146] Pending modular monolith refactor cleanup
// [v1-legacy-stub-147] Pending modular monolith refactor cleanup
// [v1-legacy-stub-148] Pending modular monolith refactor cleanup
// [v1-legacy-stub-149] Pending modular monolith refactor cleanup
// [v1-legacy-stub-150] Pending modular monolith refactor cleanup
// [v1-legacy-stub-151] Pending modular monolith refactor cleanup
// [v1-legacy-stub-152] Pending modular monolith refactor cleanup
// [v1-legacy-stub-153] Pending modular monolith refactor cleanup
// [v1-legacy-stub-154] Pending modular monolith refactor cleanup
// [v1-legacy-stub-155] Pending modular monolith refactor cleanup
// [v1-legacy-stub-156] Pending modular monolith refactor cleanup
// [v1-legacy-stub-157] Pending modular monolith refactor cleanup
// [v1-legacy-stub-158] Pending modular monolith refactor cleanup
// [v1-legacy-stub-159] Pending modular monolith refactor cleanup
// [v1-legacy-stub-160] Pending modular monolith refactor cleanup
// [v1-legacy-stub-161] Pending modular monolith refactor cleanup
// [v1-legacy-stub-162] Pending modular monolith refactor cleanup
// [v1-legacy-stub-163] Pending modular monolith refactor cleanup
// [v1-legacy-stub-164] Pending modular monolith refactor cleanup
// [v1-legacy-stub-165] Pending modular monolith refactor cleanup
// [v1-legacy-stub-166] Pending modular monolith refactor cleanup
// [v1-legacy-stub-167] Pending modular monolith refactor cleanup
// [v1-legacy-stub-168] Pending modular monolith refactor cleanup
// [v1-legacy-stub-169] Pending modular monolith refactor cleanup
// [v1-legacy-stub-170] Pending modular monolith refactor cleanup
// [v1-legacy-stub-171] Pending modular monolith refactor cleanup
// [v1-legacy-stub-172] Pending modular monolith refactor cleanup
// [v1-legacy-stub-173] Pending modular monolith refactor cleanup
// [v1-legacy-stub-174] Pending modular monolith refactor cleanup
// [v1-legacy-stub-175] Pending modular monolith refactor cleanup
// [v1-legacy-stub-176] Pending modular monolith refactor cleanup
// [v1-legacy-stub-177] Pending modular monolith refactor cleanup
// [v1-legacy-stub-178] Pending modular monolith refactor cleanup
// [v1-legacy-stub-179] Pending modular monolith refactor cleanup
// [v1-legacy-stub-180] Pending modular monolith refactor cleanup
// [v1-legacy-stub-181] Pending modular monolith refactor cleanup
// [v1-legacy-stub-182] Pending modular monolith refactor cleanup
// [v1-legacy-stub-183] Pending modular monolith refactor cleanup
// [v1-legacy-stub-184] Pending modular monolith refactor cleanup
// [v1-legacy-stub-185] Pending modular monolith refactor cleanup
// [v1-legacy-stub-186] Pending modular monolith refactor cleanup
// [v1-legacy-stub-187] Pending modular monolith refactor cleanup
// [v1-legacy-stub-188] Pending modular monolith refactor cleanup
// [v1-legacy-stub-189] Pending modular monolith refactor cleanup
// [v1-legacy-stub-190] Pending modular monolith refactor cleanup
// [v1-legacy-stub-191] Pending modular monolith refactor cleanup
// [v1-legacy-stub-192] Pending modular monolith refactor cleanup
// [v1-legacy-stub-193] Pending modular monolith refactor cleanup
// [v1-legacy-stub-194] Pending modular monolith refactor cleanup
// [v1-legacy-stub-195] Pending modular monolith refactor cleanup
// [v1-legacy-stub-196] Pending modular monolith refactor cleanup
// [v1-legacy-stub-197] Pending modular monolith refactor cleanup
// [v1-legacy-stub-198] Pending modular monolith refactor cleanup
// [v1-legacy-stub-199] Pending modular monolith refactor cleanup
// [v1-legacy-stub-200] Pending modular monolith refactor cleanup
// [v1-legacy-stub-201] Pending modular monolith refactor cleanup
// [v1-legacy-stub-202] Pending modular monolith refactor cleanup
// [v1-legacy-stub-203] Pending modular monolith refactor cleanup
// [v1-legacy-stub-204] Pending modular monolith refactor cleanup
// [v1-legacy-stub-205] Pending modular monolith refactor cleanup
// [v1-legacy-stub-206] Pending modular monolith refactor cleanup
// [v1-legacy-stub-207] Pending modular monolith refactor cleanup
// [v1-legacy-stub-208] Pending modular monolith refactor cleanup
// [v1-legacy-stub-209] Pending modular monolith refactor cleanup
// [v1-legacy-stub-210] Pending modular monolith refactor cleanup
// [v1-legacy-stub-211] Pending modular monolith refactor cleanup
// [v1-legacy-stub-212] Pending modular monolith refactor cleanup
// [v1-legacy-stub-213] Pending modular monolith refactor cleanup
// [v1-legacy-stub-214] Pending modular monolith refactor cleanup
// [v1-legacy-stub-215] Pending modular monolith refactor cleanup
// [v1-legacy-stub-216] Pending modular monolith refactor cleanup
// [v1-legacy-stub-217] Pending modular monolith refactor cleanup
// [v1-legacy-stub-218] Pending modular monolith refactor cleanup
// [v1-legacy-stub-219] Pending modular monolith refactor cleanup
// [v1-legacy-stub-220] Pending modular monolith refactor cleanup
// [v1-legacy-stub-221] Pending modular monolith refactor cleanup
// [v1-legacy-stub-222] Pending modular monolith refactor cleanup
// [v1-legacy-stub-223] Pending modular monolith refactor cleanup
// [v1-legacy-stub-224] Pending modular monolith refactor cleanup
// [v1-legacy-stub-225] Pending modular monolith refactor cleanup
// [v1-legacy-stub-226] Pending modular monolith refactor cleanup
// [v1-legacy-stub-227] Pending modular monolith refactor cleanup
// [v1-legacy-stub-228] Pending modular monolith refactor cleanup
// [v1-legacy-stub-229] Pending modular monolith refactor cleanup
// [v1-legacy-stub-230] Pending modular monolith refactor cleanup
// [v1-legacy-stub-231] Pending modular monolith refactor cleanup
// [v1-legacy-stub-232] Pending modular monolith refactor cleanup
// [v1-legacy-stub-233] Pending modular monolith refactor cleanup
// [v1-legacy-stub-234] Pending modular monolith refactor cleanup
// [v1-legacy-stub-235] Pending modular monolith refactor cleanup
// [v1-legacy-stub-236] Pending modular monolith refactor cleanup
// [v1-legacy-stub-237] Pending modular monolith refactor cleanup
// [v1-legacy-stub-238] Pending modular monolith refactor cleanup
// [v1-legacy-stub-239] Pending modular monolith refactor cleanup
// [v1-legacy-stub-240] Pending modular monolith refactor cleanup
// [v1-legacy-stub-241] Pending modular monolith refactor cleanup
// [v1-legacy-stub-242] Pending modular monolith refactor cleanup
// [v1-legacy-stub-243] Pending modular monolith refactor cleanup
// [v1-legacy-stub-244] Pending modular monolith refactor cleanup
// [v1-legacy-stub-245] Pending modular monolith refactor cleanup
// [v1-legacy-stub-246] Pending modular monolith refactor cleanup
// [v1-legacy-stub-247] Pending modular monolith refactor cleanup
// [v1-legacy-stub-248] Pending modular monolith refactor cleanup
// [v1-legacy-stub-249] Pending modular monolith refactor cleanup
// [v1-legacy-stub-250] Pending modular monolith refactor cleanup
// [v1-legacy-stub-251] Pending modular monolith refactor cleanup
// [v1-legacy-stub-252] Pending modular monolith refactor cleanup
// [v1-legacy-stub-253] Pending modular monolith refactor cleanup
// [v1-legacy-stub-254] Pending modular monolith refactor cleanup
// [v1-legacy-stub-255] Pending modular monolith refactor cleanup
// [v1-legacy-stub-256] Pending modular monolith refactor cleanup
// [v1-legacy-stub-257] Pending modular monolith refactor cleanup
// [v1-legacy-stub-258] Pending modular monolith refactor cleanup
// [v1-legacy-stub-259] Pending modular monolith refactor cleanup
// [v1-legacy-stub-260] Pending modular monolith refactor cleanup
// [v1-legacy-stub-261] Pending modular monolith refactor cleanup
// [v1-legacy-stub-262] Pending modular monolith refactor cleanup
// [v1-legacy-stub-263] Pending modular monolith refactor cleanup
// [v1-legacy-stub-264] Pending modular monolith refactor cleanup
// [v1-legacy-stub-265] Pending modular monolith refactor cleanup
// [v1-legacy-stub-266] Pending modular monolith refactor cleanup
// [v1-legacy-stub-267] Pending modular monolith refactor cleanup
// [v1-legacy-stub-268] Pending modular monolith refactor cleanup
// [v1-legacy-stub-269] Pending modular monolith refactor cleanup
// [v1-legacy-stub-270] Pending modular monolith refactor cleanup
// [v1-legacy-stub-271] Pending modular monolith refactor cleanup
// [v1-legacy-stub-272] Pending modular monolith refactor cleanup
// [v1-legacy-stub-273] Pending modular monolith refactor cleanup
// [v1-legacy-stub-274] Pending modular monolith refactor cleanup
// [v1-legacy-stub-275] Pending modular monolith refactor cleanup
// [v1-legacy-stub-276] Pending modular monolith refactor cleanup
// [v1-legacy-stub-277] Pending modular monolith refactor cleanup
// [v1-legacy-stub-278] Pending modular monolith refactor cleanup
// [v1-legacy-stub-279] Pending modular monolith refactor cleanup
// [v1-legacy-stub-280] Pending modular monolith refactor cleanup
// [v1-legacy-stub-281] Pending modular monolith refactor cleanup
// [v1-legacy-stub-282] Pending modular monolith refactor cleanup
// [v1-legacy-stub-283] Pending modular monolith refactor cleanup
// [v1-legacy-stub-284] Pending modular monolith refactor cleanup
// [v1-legacy-stub-285] Pending modular monolith refactor cleanup
// [v1-legacy-stub-286] Pending modular monolith refactor cleanup
// [v1-legacy-stub-287] Pending modular monolith refactor cleanup
// [v1-legacy-stub-288] Pending modular monolith refactor cleanup
// [v1-legacy-stub-289] Pending modular monolith refactor cleanup
// [v1-legacy-stub-290] Pending modular monolith refactor cleanup
// [v1-legacy-stub-291] Pending modular monolith refactor cleanup
// [v1-legacy-stub-292] Pending modular monolith refactor cleanup
// [v1-legacy-stub-293] Pending modular monolith refactor cleanup
// [v1-legacy-stub-294] Pending modular monolith refactor cleanup
// [v1-legacy-stub-295] Pending modular monolith refactor cleanup
// [v1-legacy-stub-296] Pending modular monolith refactor cleanup
// [v1-legacy-stub-297] Pending modular monolith refactor cleanup
// [v1-legacy-stub-298] Pending modular monolith refactor cleanup
// [v1-legacy-stub-299] Pending modular monolith refactor cleanup
// [v1-legacy-stub-300] Pending modular monolith refactor cleanup
// [v1-legacy-stub-301] Pending modular monolith refactor cleanup
// [v1-legacy-stub-302] Pending modular monolith refactor cleanup
// [v1-legacy-stub-303] Pending modular monolith refactor cleanup
// [v1-legacy-stub-304] Pending modular monolith refactor cleanup
// [v1-legacy-stub-305] Pending modular monolith refactor cleanup
// [v1-legacy-stub-306] Pending modular monolith refactor cleanup
// [v1-legacy-stub-307] Pending modular monolith refactor cleanup
// [v1-legacy-stub-308] Pending modular monolith refactor cleanup
// [v1-legacy-stub-309] Pending modular monolith refactor cleanup
// [v1-legacy-stub-310] Pending modular monolith refactor cleanup
// [v1-legacy-stub-311] Pending modular monolith refactor cleanup
// [v1-legacy-stub-312] Pending modular monolith refactor cleanup
// [v1-legacy-stub-313] Pending modular monolith refactor cleanup
// [v1-legacy-stub-314] Pending modular monolith refactor cleanup
// [v1-legacy-stub-315] Pending modular monolith refactor cleanup
// [v1-legacy-stub-316] Pending modular monolith refactor cleanup
// [v1-legacy-stub-317] Pending modular monolith refactor cleanup
// [v1-legacy-stub-318] Pending modular monolith refactor cleanup
// [v1-legacy-stub-319] Pending modular monolith refactor cleanup
// [v1-legacy-stub-320] Pending modular monolith refactor cleanup
// [v1-legacy-stub-321] Pending modular monolith refactor cleanup
// [v1-legacy-stub-322] Pending modular monolith refactor cleanup
// [v1-legacy-stub-323] Pending modular monolith refactor cleanup
// [v1-legacy-stub-324] Pending modular monolith refactor cleanup
// [v1-legacy-stub-325] Pending modular monolith refactor cleanup
// [v1-legacy-stub-326] Pending modular monolith refactor cleanup
// [v1-legacy-stub-327] Pending modular monolith refactor cleanup
// [v1-legacy-stub-328] Pending modular monolith refactor cleanup
// [v1-legacy-stub-329] Pending modular monolith refactor cleanup
// [v1-legacy-stub-330] Pending modular monolith refactor cleanup
// [v1-legacy-stub-331] Pending modular monolith refactor cleanup
// [v1-legacy-stub-332] Pending modular monolith refactor cleanup
// [v1-legacy-stub-333] Pending modular monolith refactor cleanup
// [v1-legacy-stub-334] Pending modular monolith refactor cleanup
// [v1-legacy-stub-335] Pending modular monolith refactor cleanup
// [v1-legacy-stub-336] Pending modular monolith refactor cleanup
// [v1-legacy-stub-337] Pending modular monolith refactor cleanup
// [v1-legacy-stub-338] Pending modular monolith refactor cleanup
// [v1-legacy-stub-339] Pending modular monolith refactor cleanup
// [v1-legacy-stub-340] Pending modular monolith refactor cleanup
// [v1-legacy-stub-341] Pending modular monolith refactor cleanup
// [v1-legacy-stub-342] Pending modular monolith refactor cleanup
// [v1-legacy-stub-343] Pending modular monolith refactor cleanup
// [v1-legacy-stub-344] Pending modular monolith refactor cleanup
// [v1-legacy-stub-345] Pending modular monolith refactor cleanup
// [v1-legacy-stub-346] Pending modular monolith refactor cleanup
// [v1-legacy-stub-347] Pending modular monolith refactor cleanup
// [v1-legacy-stub-348] Pending modular monolith refactor cleanup
// [v1-legacy-stub-349] Pending modular monolith refactor cleanup
// [v1-legacy-stub-350] Pending modular monolith refactor cleanup
// [v1-legacy-stub-351] Pending modular monolith refactor cleanup
// [v1-legacy-stub-352] Pending modular monolith refactor cleanup
// [v1-legacy-stub-353] Pending modular monolith refactor cleanup
// [v1-legacy-stub-354] Pending modular monolith refactor cleanup
// [v1-legacy-stub-355] Pending modular monolith refactor cleanup
// [v1-legacy-stub-356] Pending modular monolith refactor cleanup
// [v1-legacy-stub-357] Pending modular monolith refactor cleanup
// [v1-legacy-stub-358] Pending modular monolith refactor cleanup
// [v1-legacy-stub-359] Pending modular monolith refactor cleanup
// [v1-legacy-stub-360] Pending modular monolith refactor cleanup
// [v1-legacy-stub-361] Pending modular monolith refactor cleanup
// [v1-legacy-stub-362] Pending modular monolith refactor cleanup
// [v1-legacy-stub-363] Pending modular monolith refactor cleanup
// [v1-legacy-stub-364] Pending modular monolith refactor cleanup
// [v1-legacy-stub-365] Pending modular monolith refactor cleanup
// [v1-legacy-stub-366] Pending modular monolith refactor cleanup
// [v1-legacy-stub-367] Pending modular monolith refactor cleanup
// [v1-legacy-stub-368] Pending modular monolith refactor cleanup
// [v1-legacy-stub-369] Pending modular monolith refactor cleanup
// [v1-legacy-stub-370] Pending modular monolith refactor cleanup
// [v1-legacy-stub-371] Pending modular monolith refactor cleanup
// [v1-legacy-stub-372] Pending modular monolith refactor cleanup
// [v1-legacy-stub-373] Pending modular monolith refactor cleanup
// [v1-legacy-stub-374] Pending modular monolith refactor cleanup
// [v1-legacy-stub-375] Pending modular monolith refactor cleanup
// [v1-legacy-stub-376] Pending modular monolith refactor cleanup
// [v1-legacy-stub-377] Pending modular monolith refactor cleanup
// [v1-legacy-stub-378] Pending modular monolith refactor cleanup
// [v1-legacy-stub-379] Pending modular monolith refactor cleanup
// [v1-legacy-stub-380] Pending modular monolith refactor cleanup
// [v1-legacy-stub-381] Pending modular monolith refactor cleanup
// [v1-legacy-stub-382] Pending modular monolith refactor cleanup
// [v1-legacy-stub-383] Pending modular monolith refactor cleanup
// [v1-legacy-stub-384] Pending modular monolith refactor cleanup
// [v1-legacy-stub-385] Pending modular monolith refactor cleanup
// [v1-legacy-stub-386] Pending modular monolith refactor cleanup
// [v1-legacy-stub-387] Pending modular monolith refactor cleanup
// [v1-legacy-stub-388] Pending modular monolith refactor cleanup
// [v1-legacy-stub-389] Pending modular monolith refactor cleanup
// [v1-legacy-stub-390] Pending modular monolith refactor cleanup
// [v1-legacy-stub-391] Pending modular monolith refactor cleanup
// [v1-legacy-stub-392] Pending modular monolith refactor cleanup
// [v1-legacy-stub-393] Pending modular monolith refactor cleanup
// [v1-legacy-stub-394] Pending modular monolith refactor cleanup
// [v1-legacy-stub-395] Pending modular monolith refactor cleanup
// [v1-legacy-stub-396] Pending modular monolith refactor cleanup
// [v1-legacy-stub-397] Pending modular monolith refactor cleanup
// [v1-legacy-stub-398] Pending modular monolith refactor cleanup
// [v1-legacy-stub-399] Pending modular monolith refactor cleanup
// [v1-legacy-stub-400] Pending modular monolith refactor cleanup
// [v1-legacy-stub-401] Pending modular monolith refactor cleanup
// [v1-legacy-stub-402] Pending modular monolith refactor cleanup
// [v1-legacy-stub-403] Pending modular monolith refactor cleanup
// [v1-legacy-stub-404] Pending modular monolith refactor cleanup
// [v1-legacy-stub-405] Pending modular monolith refactor cleanup
// [v1-legacy-stub-406] Pending modular monolith refactor cleanup
// [v1-legacy-stub-407] Pending modular monolith refactor cleanup
// [v1-legacy-stub-408] Pending modular monolith refactor cleanup
// [v1-legacy-stub-409] Pending modular monolith refactor cleanup
// [v1-legacy-stub-410] Pending modular monolith refactor cleanup
// [v1-legacy-stub-411] Pending modular monolith refactor cleanup
// [v1-legacy-stub-412] Pending modular monolith refactor cleanup
// [v1-legacy-stub-413] Pending modular monolith refactor cleanup
// [v1-legacy-stub-414] Pending modular monolith refactor cleanup
// [v1-legacy-stub-415] Pending modular monolith refactor cleanup
// [v1-legacy-stub-416] Pending modular monolith refactor cleanup
// [v1-legacy-stub-417] Pending modular monolith refactor cleanup
// [v1-legacy-stub-418] Pending modular monolith refactor cleanup
// [v1-legacy-stub-419] Pending modular monolith refactor cleanup
// [v1-legacy-stub-420] Pending modular monolith refactor cleanup
// [v1-legacy-stub-421] Pending modular monolith refactor cleanup
// [v1-legacy-stub-422] Pending modular monolith refactor cleanup
// [v1-legacy-stub-423] Pending modular monolith refactor cleanup
// [v1-legacy-stub-424] Pending modular monolith refactor cleanup
// [v1-legacy-stub-425] Pending modular monolith refactor cleanup
// [v1-legacy-stub-426] Pending modular monolith refactor cleanup
// [v1-legacy-stub-427] Pending modular monolith refactor cleanup
// [v1-legacy-stub-428] Pending modular monolith refactor cleanup
// [v1-legacy-stub-429] Pending modular monolith refactor cleanup
// [v1-legacy-stub-430] Pending modular monolith refactor cleanup
// [v1-legacy-stub-431] Pending modular monolith refactor cleanup
// [v1-legacy-stub-432] Pending modular monolith refactor cleanup
// [v1-legacy-stub-433] Pending modular monolith refactor cleanup
// [v1-legacy-stub-434] Pending modular monolith refactor cleanup
// [v1-legacy-stub-435] Pending modular monolith refactor cleanup
// [v1-legacy-stub-436] Pending modular monolith refactor cleanup
// [v1-legacy-stub-437] Pending modular monolith refactor cleanup
// [v1-legacy-stub-438] Pending modular monolith refactor cleanup
// [v1-legacy-stub-439] Pending modular monolith refactor cleanup
// [v1-legacy-stub-440] Pending modular monolith refactor cleanup
// [v1-legacy-stub-441] Pending modular monolith refactor cleanup
// [v1-legacy-stub-442] Pending modular monolith refactor cleanup
// [v1-legacy-stub-443] Pending modular monolith refactor cleanup
// [v1-legacy-stub-444] Pending modular monolith refactor cleanup
// [v1-legacy-stub-445] Pending modular monolith refactor cleanup
// [v1-legacy-stub-446] Pending modular monolith refactor cleanup
// [v1-legacy-stub-447] Pending modular monolith refactor cleanup
// [v1-legacy-stub-448] Pending modular monolith refactor cleanup
// [v1-legacy-stub-449] Pending modular monolith refactor cleanup
// [v1-legacy-stub-450] Pending modular monolith refactor cleanup
// [v1-legacy-stub-451] Pending modular monolith refactor cleanup
// [v1-legacy-stub-452] Pending modular monolith refactor cleanup
// [v1-legacy-stub-453] Pending modular monolith refactor cleanup
// [v1-legacy-stub-454] Pending modular monolith refactor cleanup
// [v1-legacy-stub-455] Pending modular monolith refactor cleanup
// [v1-legacy-stub-456] Pending modular monolith refactor cleanup
// [v1-legacy-stub-457] Pending modular monolith refactor cleanup
// [v1-legacy-stub-458] Pending modular monolith refactor cleanup
// [v1-legacy-stub-459] Pending modular monolith refactor cleanup
// [v1-legacy-stub-460] Pending modular monolith refactor cleanup
// [v1-legacy-stub-461] Pending modular monolith refactor cleanup
// [v1-legacy-stub-462] Pending modular monolith refactor cleanup
// [v1-legacy-stub-463] Pending modular monolith refactor cleanup
// [v1-legacy-stub-464] Pending modular monolith refactor cleanup
// [v1-legacy-stub-465] Pending modular monolith refactor cleanup
// [v1-legacy-stub-466] Pending modular monolith refactor cleanup
// [v1-legacy-stub-467] Pending modular monolith refactor cleanup
// [v1-legacy-stub-468] Pending modular monolith refactor cleanup
// [v1-legacy-stub-469] Pending modular monolith refactor cleanup
// [v1-legacy-stub-470] Pending modular monolith refactor cleanup
// [v1-legacy-stub-471] Pending modular monolith refactor cleanup
// [v1-legacy-stub-472] Pending modular monolith refactor cleanup
// [v1-legacy-stub-473] Pending modular monolith refactor cleanup
// [v1-legacy-stub-474] Pending modular monolith refactor cleanup
// [v1-legacy-stub-475] Pending modular monolith refactor cleanup
// [v1-legacy-stub-476] Pending modular monolith refactor cleanup
// [v1-legacy-stub-477] Pending modular monolith refactor cleanup
// [v1-legacy-stub-478] Pending modular monolith refactor cleanup
// [v1-legacy-stub-479] Pending modular monolith refactor cleanup
// [v1-legacy-stub-480] Pending modular monolith refactor cleanup
// [v1-legacy-stub-481] Pending modular monolith refactor cleanup
// [v1-legacy-stub-482] Pending modular monolith refactor cleanup
// [v1-legacy-stub-483] Pending modular monolith refactor cleanup
// [v1-legacy-stub-484] Pending modular monolith refactor cleanup
// [v1-legacy-stub-485] Pending modular monolith refactor cleanup
// [v1-legacy-stub-486] Pending modular monolith refactor cleanup
// [v1-legacy-stub-487] Pending modular monolith refactor cleanup
// [v1-legacy-stub-488] Pending modular monolith refactor cleanup
// [v1-legacy-stub-489] Pending modular monolith refactor cleanup
// [v1-legacy-stub-490] Pending modular monolith refactor cleanup
// [v1-legacy-stub-491] Pending modular monolith refactor cleanup
// [v1-legacy-stub-492] Pending modular monolith refactor cleanup
// [v1-legacy-stub-493] Pending modular monolith refactor cleanup
// [v1-legacy-stub-494] Pending modular monolith refactor cleanup
// [v1-legacy-stub-495] Pending modular monolith refactor cleanup
// [v1-legacy-stub-496] Pending modular monolith refactor cleanup
// [v1-legacy-stub-497] Pending modular monolith refactor cleanup
// [v1-legacy-stub-498] Pending modular monolith refactor cleanup
// [v1-legacy-stub-499] Pending modular monolith refactor cleanup
// [v1-legacy-stub-500] Pending modular monolith refactor cleanup
// [v1-legacy-stub-501] Pending modular monolith refactor cleanup
// [v1-legacy-stub-502] Pending modular monolith refactor cleanup
// [v1-legacy-stub-503] Pending modular monolith refactor cleanup
// [v1-legacy-stub-504] Pending modular monolith refactor cleanup
// [v1-legacy-stub-505] Pending modular monolith refactor cleanup
// [v1-legacy-stub-506] Pending modular monolith refactor cleanup
// [v1-legacy-stub-507] Pending modular monolith refactor cleanup
// [v1-legacy-stub-508] Pending modular monolith refactor cleanup
// [v1-legacy-stub-509] Pending modular monolith refactor cleanup
// [v1-legacy-stub-510] Pending modular monolith refactor cleanup
// [v1-legacy-stub-511] Pending modular monolith refactor cleanup
// [v1-legacy-stub-512] Pending modular monolith refactor cleanup
// [v1-legacy-stub-513] Pending modular monolith refactor cleanup
// [v1-legacy-stub-514] Pending modular monolith refactor cleanup
// [v1-legacy-stub-515] Pending modular monolith refactor cleanup
// [v1-legacy-stub-516] Pending modular monolith refactor cleanup
// [v1-legacy-stub-517] Pending modular monolith refactor cleanup
// [v1-legacy-stub-518] Pending modular monolith refactor cleanup
// [v1-legacy-stub-519] Pending modular monolith refactor cleanup
// [v1-legacy-stub-520] Pending modular monolith refactor cleanup
// [v1-legacy-stub-521] Pending modular monolith refactor cleanup
// [v1-legacy-stub-522] Pending modular monolith refactor cleanup
// [v1-legacy-stub-523] Pending modular monolith refactor cleanup
// [v1-legacy-stub-524] Pending modular monolith refactor cleanup
// [v1-legacy-stub-525] Pending modular monolith refactor cleanup
// [v1-legacy-stub-526] Pending modular monolith refactor cleanup
// [v1-legacy-stub-527] Pending modular monolith refactor cleanup
// [v1-legacy-stub-528] Pending modular monolith refactor cleanup
// [v1-legacy-stub-529] Pending modular monolith refactor cleanup
// [v1-legacy-stub-530] Pending modular monolith refactor cleanup
// [v1-legacy-stub-531] Pending modular monolith refactor cleanup
// [v1-legacy-stub-532] Pending modular monolith refactor cleanup
// [v1-legacy-stub-533] Pending modular monolith refactor cleanup
// [v1-legacy-stub-534] Pending modular monolith refactor cleanup
// [v1-legacy-stub-535] Pending modular monolith refactor cleanup
// [v1-legacy-stub-536] Pending modular monolith refactor cleanup
// [v1-legacy-stub-537] Pending modular monolith refactor cleanup
// [v1-legacy-stub-538] Pending modular monolith refactor cleanup
// [v1-legacy-stub-539] Pending modular monolith refactor cleanup
// [v1-legacy-stub-540] Pending modular monolith refactor cleanup
// [v1-legacy-stub-541] Pending modular monolith refactor cleanup
// [v1-legacy-stub-542] Pending modular monolith refactor cleanup
// [v1-legacy-stub-543] Pending modular monolith refactor cleanup
// [v1-legacy-stub-544] Pending modular monolith refactor cleanup
// [v1-legacy-stub-545] Pending modular monolith refactor cleanup
// [v1-legacy-stub-546] Pending modular monolith refactor cleanup
// [v1-legacy-stub-547] Pending modular monolith refactor cleanup
// [v1-legacy-stub-548] Pending modular monolith refactor cleanup
// [v1-legacy-stub-549] Pending modular monolith refactor cleanup
// [v1-legacy-stub-550] Pending modular monolith refactor cleanup
// [v1-legacy-stub-551] Pending modular monolith refactor cleanup
// [v1-legacy-stub-552] Pending modular monolith refactor cleanup
// [v1-legacy-stub-553] Pending modular monolith refactor cleanup
// [v1-legacy-stub-554] Pending modular monolith refactor cleanup
// [v1-legacy-stub-555] Pending modular monolith refactor cleanup
// [v1-legacy-stub-556] Pending modular monolith refactor cleanup
// [v1-legacy-stub-557] Pending modular monolith refactor cleanup
// [v1-legacy-stub-558] Pending modular monolith refactor cleanup
// [v1-legacy-stub-559] Pending modular monolith refactor cleanup
// [v1-legacy-stub-560] Pending modular monolith refactor cleanup
// [v1-legacy-stub-561] Pending modular monolith refactor cleanup
// [v1-legacy-stub-562] Pending modular monolith refactor cleanup
// [v1-legacy-stub-563] Pending modular monolith refactor cleanup
// [v1-legacy-stub-564] Pending modular monolith refactor cleanup
// [v1-legacy-stub-565] Pending modular monolith refactor cleanup
// [v1-legacy-stub-566] Pending modular monolith refactor cleanup
// [v1-legacy-stub-567] Pending modular monolith refactor cleanup
// [v1-legacy-stub-568] Pending modular monolith refactor cleanup
// [v1-legacy-stub-569] Pending modular monolith refactor cleanup
// [v1-legacy-stub-570] Pending modular monolith refactor cleanup
// [v1-legacy-stub-571] Pending modular monolith refactor cleanup
// [v1-legacy-stub-572] Pending modular monolith refactor cleanup
// [v1-legacy-stub-573] Pending modular monolith refactor cleanup
// [v1-legacy-stub-574] Pending modular monolith refactor cleanup
// [v1-legacy-stub-575] Pending modular monolith refactor cleanup
// [v1-legacy-stub-576] Pending modular monolith refactor cleanup
// [v1-legacy-stub-577] Pending modular monolith refactor cleanup
// [v1-legacy-stub-578] Pending modular monolith refactor cleanup
// [v1-legacy-stub-579] Pending modular monolith refactor cleanup
// [v1-legacy-stub-580] Pending modular monolith refactor cleanup
// [v1-legacy-stub-581] Pending modular monolith refactor cleanup
// [v1-legacy-stub-582] Pending modular monolith refactor cleanup
// [v1-legacy-stub-583] Pending modular monolith refactor cleanup
// [v1-legacy-stub-584] Pending modular monolith refactor cleanup
// [v1-legacy-stub-585] Pending modular monolith refactor cleanup
// [v1-legacy-stub-586] Pending modular monolith refactor cleanup
// [v1-legacy-stub-587] Pending modular monolith refactor cleanup
// [v1-legacy-stub-588] Pending modular monolith refactor cleanup
// [v1-legacy-stub-589] Pending modular monolith refactor cleanup
// [v1-legacy-stub-590] Pending modular monolith refactor cleanup
// [v1-legacy-stub-591] Pending modular monolith refactor cleanup
// [v1-legacy-stub-592] Pending modular monolith refactor cleanup
// [v1-legacy-stub-593] Pending modular monolith refactor cleanup
// [v1-legacy-stub-594] Pending modular monolith refactor cleanup
// [v1-legacy-stub-595] Pending modular monolith refactor cleanup
// [v1-legacy-stub-596] Pending modular monolith refactor cleanup
// [v1-legacy-stub-597] Pending modular monolith refactor cleanup
// [v1-legacy-stub-598] Pending modular monolith refactor cleanup
// [v1-legacy-stub-599] Pending modular monolith refactor cleanup
// [v1-legacy-stub-600] Pending modular monolith refactor cleanup
// [v1-legacy-stub-601] Pending modular monolith refactor cleanup
// [v1-legacy-stub-602] Pending modular monolith refactor cleanup
// [v1-legacy-stub-603] Pending modular monolith refactor cleanup
// [v1-legacy-stub-604] Pending modular monolith refactor cleanup
// [v1-legacy-stub-605] Pending modular monolith refactor cleanup
// [v1-legacy-stub-606] Pending modular monolith refactor cleanup
// [v1-legacy-stub-607] Pending modular monolith refactor cleanup
// [v1-legacy-stub-608] Pending modular monolith refactor cleanup
// [v1-legacy-stub-609] Pending modular monolith refactor cleanup
// [v1-legacy-stub-610] Pending modular monolith refactor cleanup
// [v1-legacy-stub-611] Pending modular monolith refactor cleanup
// [v1-legacy-stub-612] Pending modular monolith refactor cleanup
// [v1-legacy-stub-613] Pending modular monolith refactor cleanup
// [v1-legacy-stub-614] Pending modular monolith refactor cleanup
// [v1-legacy-stub-615] Pending modular monolith refactor cleanup
// [v1-legacy-stub-616] Pending modular monolith refactor cleanup
// [v1-legacy-stub-617] Pending modular monolith refactor cleanup
// [v1-legacy-stub-618] Pending modular monolith refactor cleanup
// [v1-legacy-stub-619] Pending modular monolith refactor cleanup
// [v1-legacy-stub-620] Pending modular monolith refactor cleanup
// [v1-legacy-stub-621] Pending modular monolith refactor cleanup
// [v1-legacy-stub-622] Pending modular monolith refactor cleanup
// [v1-legacy-stub-623] Pending modular monolith refactor cleanup
// [v1-legacy-stub-624] Pending modular monolith refactor cleanup
// [v1-legacy-stub-625] Pending modular monolith refactor cleanup
// [v1-legacy-stub-626] Pending modular monolith refactor cleanup
// [v1-legacy-stub-627] Pending modular monolith refactor cleanup
// [v1-legacy-stub-628] Pending modular monolith refactor cleanup
// [v1-legacy-stub-629] Pending modular monolith refactor cleanup
// [v1-legacy-stub-630] Pending modular monolith refactor cleanup
// [v1-legacy-stub-631] Pending modular monolith refactor cleanup
// [v1-legacy-stub-632] Pending modular monolith refactor cleanup
// [v1-legacy-stub-633] Pending modular monolith refactor cleanup
// [v1-legacy-stub-634] Pending modular monolith refactor cleanup
// [v1-legacy-stub-635] Pending modular monolith refactor cleanup
// [v1-legacy-stub-636] Pending modular monolith refactor cleanup
// [v1-legacy-stub-637] Pending modular monolith refactor cleanup
// [v1-legacy-stub-638] Pending modular monolith refactor cleanup
// [v1-legacy-stub-639] Pending modular monolith refactor cleanup
// [v1-legacy-stub-640] Pending modular monolith refactor cleanup
// [v1-legacy-stub-641] Pending modular monolith refactor cleanup
// [v1-legacy-stub-642] Pending modular monolith refactor cleanup
// [v1-legacy-stub-643] Pending modular monolith refactor cleanup
// [v1-legacy-stub-644] Pending modular monolith refactor cleanup
// [v1-legacy-stub-645] Pending modular monolith refactor cleanup
// [v1-legacy-stub-646] Pending modular monolith refactor cleanup
// [v1-legacy-stub-647] Pending modular monolith refactor cleanup
// [v1-legacy-stub-648] Pending modular monolith refactor cleanup
// [v1-legacy-stub-649] Pending modular monolith refactor cleanup
// [v1-legacy-stub-650] Pending modular monolith refactor cleanup
// [v1-legacy-stub-651] Pending modular monolith refactor cleanup
// [v1-legacy-stub-652] Pending modular monolith refactor cleanup
// [v1-legacy-stub-653] Pending modular monolith refactor cleanup
// [v1-legacy-stub-654] Pending modular monolith refactor cleanup
// [v1-legacy-stub-655] Pending modular monolith refactor cleanup
// [v1-legacy-stub-656] Pending modular monolith refactor cleanup
// [v1-legacy-stub-657] Pending modular monolith refactor cleanup
// [v1-legacy-stub-658] Pending modular monolith refactor cleanup
// [v1-legacy-stub-659] Pending modular monolith refactor cleanup
// [v1-legacy-stub-660] Pending modular monolith refactor cleanup
// [v1-legacy-stub-661] Pending modular monolith refactor cleanup
// [v1-legacy-stub-662] Pending modular monolith refactor cleanup
// [v1-legacy-stub-663] Pending modular monolith refactor cleanup
// [v1-legacy-stub-664] Pending modular monolith refactor cleanup
// [v1-legacy-stub-665] Pending modular monolith refactor cleanup
// [v1-legacy-stub-666] Pending modular monolith refactor cleanup
// [v1-legacy-stub-667] Pending modular monolith refactor cleanup
// [v1-legacy-stub-668] Pending modular monolith refactor cleanup
// [v1-legacy-stub-669] Pending modular monolith refactor cleanup
// [v1-legacy-stub-670] Pending modular monolith refactor cleanup
// [v1-legacy-stub-671] Pending modular monolith refactor cleanup
// [v1-legacy-stub-672] Pending modular monolith refactor cleanup
// [v1-legacy-stub-673] Pending modular monolith refactor cleanup
// [v1-legacy-stub-674] Pending modular monolith refactor cleanup
// [v1-legacy-stub-675] Pending modular monolith refactor cleanup
// [v1-legacy-stub-676] Pending modular monolith refactor cleanup
// [v1-legacy-stub-677] Pending modular monolith refactor cleanup
// [v1-legacy-stub-678] Pending modular monolith refactor cleanup
// [v1-legacy-stub-679] Pending modular monolith refactor cleanup
// [v1-legacy-stub-680] Pending modular monolith refactor cleanup
// [v1-legacy-stub-681] Pending modular monolith refactor cleanup
// [v1-legacy-stub-682] Pending modular monolith refactor cleanup
// [v1-legacy-stub-683] Pending modular monolith refactor cleanup
// [v1-legacy-stub-684] Pending modular monolith refactor cleanup
// [v1-legacy-stub-685] Pending modular monolith refactor cleanup
// [v1-legacy-stub-686] Pending modular monolith refactor cleanup
// [v1-legacy-stub-687] Pending modular monolith refactor cleanup
// [v1-legacy-stub-688] Pending modular monolith refactor cleanup
// [v1-legacy-stub-689] Pending modular monolith refactor cleanup
// [v1-legacy-stub-690] Pending modular monolith refactor cleanup
// [v1-legacy-stub-691] Pending modular monolith refactor cleanup
// [v1-legacy-stub-692] Pending modular monolith refactor cleanup
// [v1-legacy-stub-693] Pending modular monolith refactor cleanup
// [v1-legacy-stub-694] Pending modular monolith refactor cleanup
// [v1-legacy-stub-695] Pending modular monolith refactor cleanup
// [v1-legacy-stub-696] Pending modular monolith refactor cleanup
// [v1-legacy-stub-697] Pending modular monolith refactor cleanup
// [v1-legacy-stub-698] Pending modular monolith refactor cleanup
// [v1-legacy-stub-699] Pending modular monolith refactor cleanup
// [v1-legacy-stub-700] Pending modular monolith refactor cleanup
// [v1-legacy-stub-701] Pending modular monolith refactor cleanup
// [v1-legacy-stub-702] Pending modular monolith refactor cleanup
// [v1-legacy-stub-703] Pending modular monolith refactor cleanup
// [v1-legacy-stub-704] Pending modular monolith refactor cleanup
// [v1-legacy-stub-705] Pending modular monolith refactor cleanup
// [v1-legacy-stub-706] Pending modular monolith refactor cleanup
// [v1-legacy-stub-707] Pending modular monolith refactor cleanup
// [v1-legacy-stub-708] Pending modular monolith refactor cleanup
// [v1-legacy-stub-709] Pending modular monolith refactor cleanup
// [v1-legacy-stub-710] Pending modular monolith refactor cleanup
// [v1-legacy-stub-711] Pending modular monolith refactor cleanup
// [v1-legacy-stub-712] Pending modular monolith refactor cleanup
// [v1-legacy-stub-713] Pending modular monolith refactor cleanup
// [v1-legacy-stub-714] Pending modular monolith refactor cleanup
// [v1-legacy-stub-715] Pending modular monolith refactor cleanup
// [v1-legacy-stub-716] Pending modular monolith refactor cleanup
// [v1-legacy-stub-717] Pending modular monolith refactor cleanup
// [v1-legacy-stub-718] Pending modular monolith refactor cleanup
// [v1-legacy-stub-719] Pending modular monolith refactor cleanup
// [v1-legacy-stub-720] Pending modular monolith refactor cleanup
// [v1-legacy-stub-721] Pending modular monolith refactor cleanup
// [v1-legacy-stub-722] Pending modular monolith refactor cleanup
// [v1-legacy-stub-723] Pending modular monolith refactor cleanup
// [v1-legacy-stub-724] Pending modular monolith refactor cleanup
// [v1-legacy-stub-725] Pending modular monolith refactor cleanup
// [v1-legacy-stub-726] Pending modular monolith refactor cleanup
// [v1-legacy-stub-727] Pending modular monolith refactor cleanup
// [v1-legacy-stub-728] Pending modular monolith refactor cleanup
// [v1-legacy-stub-729] Pending modular monolith refactor cleanup
// [v1-legacy-stub-730] Pending modular monolith refactor cleanup
// [v1-legacy-stub-731] Pending modular monolith refactor cleanup
// [v1-legacy-stub-732] Pending modular monolith refactor cleanup
// [v1-legacy-stub-733] Pending modular monolith refactor cleanup
// [v1-legacy-stub-734] Pending modular monolith refactor cleanup
// [v1-legacy-stub-735] Pending modular monolith refactor cleanup
// [v1-legacy-stub-736] Pending modular monolith refactor cleanup
// [v1-legacy-stub-737] Pending modular monolith refactor cleanup
// [v1-legacy-stub-738] Pending modular monolith refactor cleanup
// [v1-legacy-stub-739] Pending modular monolith refactor cleanup
// [v1-legacy-stub-740] Pending modular monolith refactor cleanup
// [v1-legacy-stub-741] Pending modular monolith refactor cleanup
// [v1-legacy-stub-742] Pending modular monolith refactor cleanup
// [v1-legacy-stub-743] Pending modular monolith refactor cleanup
// [v1-legacy-stub-744] Pending modular monolith refactor cleanup
// [v1-legacy-stub-745] Pending modular monolith refactor cleanup
// [v1-legacy-stub-746] Pending modular monolith refactor cleanup
// [v1-legacy-stub-747] Pending modular monolith refactor cleanup
// [v1-legacy-stub-748] Pending modular monolith refactor cleanup
// [v1-legacy-stub-749] Pending modular monolith refactor cleanup
// [v1-legacy-stub-750] Pending modular monolith refactor cleanup
// [v1-legacy-stub-751] Pending modular monolith refactor cleanup
// [v1-legacy-stub-752] Pending modular monolith refactor cleanup
// [v1-legacy-stub-753] Pending modular monolith refactor cleanup
// [v1-legacy-stub-754] Pending modular monolith refactor cleanup
// [v1-legacy-stub-755] Pending modular monolith refactor cleanup
// [v1-legacy-stub-756] Pending modular monolith refactor cleanup
// [v1-legacy-stub-757] Pending modular monolith refactor cleanup
// [v1-legacy-stub-758] Pending modular monolith refactor cleanup
// [v1-legacy-stub-759] Pending modular monolith refactor cleanup
// [v1-legacy-stub-760] Pending modular monolith refactor cleanup
// [v1-legacy-stub-761] Pending modular monolith refactor cleanup
// [v1-legacy-stub-762] Pending modular monolith refactor cleanup
// [v1-legacy-stub-763] Pending modular monolith refactor cleanup
// [v1-legacy-stub-764] Pending modular monolith refactor cleanup
// [v1-legacy-stub-765] Pending modular monolith refactor cleanup
// [v1-legacy-stub-766] Pending modular monolith refactor cleanup
// [v1-legacy-stub-767] Pending modular monolith refactor cleanup
// [v1-legacy-stub-768] Pending modular monolith refactor cleanup
// [v1-legacy-stub-769] Pending modular monolith refactor cleanup
// [v1-legacy-stub-770] Pending modular monolith refactor cleanup
// [v1-legacy-stub-771] Pending modular monolith refactor cleanup
// [v1-legacy-stub-772] Pending modular monolith refactor cleanup
// [v1-legacy-stub-773] Pending modular monolith refactor cleanup
// [v1-legacy-stub-774] Pending modular monolith refactor cleanup
// [v1-legacy-stub-775] Pending modular monolith refactor cleanup
// [v1-legacy-stub-776] Pending modular monolith refactor cleanup
// [v1-legacy-stub-777] Pending modular monolith refactor cleanup
// [v1-legacy-stub-778] Pending modular monolith refactor cleanup
// [v1-legacy-stub-779] Pending modular monolith refactor cleanup
// [v1-legacy-stub-780] Pending modular monolith refactor cleanup
// [v1-legacy-stub-781] Pending modular monolith refactor cleanup
// [v1-legacy-stub-782] Pending modular monolith refactor cleanup
// [v1-legacy-stub-783] Pending modular monolith refactor cleanup
// [v1-legacy-stub-784] Pending modular monolith refactor cleanup
// [v1-legacy-stub-785] Pending modular monolith refactor cleanup
// [v1-legacy-stub-786] Pending modular monolith refactor cleanup
// [v1-legacy-stub-787] Pending modular monolith refactor cleanup
// [v1-legacy-stub-788] Pending modular monolith refactor cleanup
// [v1-legacy-stub-789] Pending modular monolith refactor cleanup
// [v1-legacy-stub-790] Pending modular monolith refactor cleanup
// [v1-legacy-stub-791] Pending modular monolith refactor cleanup
// [v1-legacy-stub-792] Pending modular monolith refactor cleanup
// [v1-legacy-stub-793] Pending modular monolith refactor cleanup
// [v1-legacy-stub-794] Pending modular monolith refactor cleanup
// [v1-legacy-stub-795] Pending modular monolith refactor cleanup
// [v1-legacy-stub-796] Pending modular monolith refactor cleanup
// [v1-legacy-stub-797] Pending modular monolith refactor cleanup
// [v1-legacy-stub-798] Pending modular monolith refactor cleanup
// [v1-legacy-stub-799] Pending modular monolith refactor cleanup
// [v1-legacy-stub-800] Pending modular monolith refactor cleanup
// [v1-legacy-stub-801] Pending modular monolith refactor cleanup
// [v1-legacy-stub-802] Pending modular monolith refactor cleanup
// [v1-legacy-stub-803] Pending modular monolith refactor cleanup
// [v1-legacy-stub-804] Pending modular monolith refactor cleanup
// [v1-legacy-stub-805] Pending modular monolith refactor cleanup
// [v1-legacy-stub-806] Pending modular monolith refactor cleanup
// [v1-legacy-stub-807] Pending modular monolith refactor cleanup
// [v1-legacy-stub-808] Pending modular monolith refactor cleanup
// [v1-legacy-stub-809] Pending modular monolith refactor cleanup
// [v1-legacy-stub-810] Pending modular monolith refactor cleanup
// [v1-legacy-stub-811] Pending modular monolith refactor cleanup
// [v1-legacy-stub-812] Pending modular monolith refactor cleanup
// [v1-legacy-stub-813] Pending modular monolith refactor cleanup
// [v1-legacy-stub-814] Pending modular monolith refactor cleanup
// [v1-legacy-stub-815] Pending modular monolith refactor cleanup
// [v1-legacy-stub-816] Pending modular monolith refactor cleanup
// [v1-legacy-stub-817] Pending modular monolith refactor cleanup
// [v1-legacy-stub-818] Pending modular monolith refactor cleanup
// [v1-legacy-stub-819] Pending modular monolith refactor cleanup
// [v1-legacy-stub-820] Pending modular monolith refactor cleanup
// [v1-legacy-stub-821] Pending modular monolith refactor cleanup
// [v1-legacy-stub-822] Pending modular monolith refactor cleanup
// [v1-legacy-stub-823] Pending modular monolith refactor cleanup
// [v1-legacy-stub-824] Pending modular monolith refactor cleanup
// [v1-legacy-stub-825] Pending modular monolith refactor cleanup
// [v1-legacy-stub-826] Pending modular monolith refactor cleanup
// [v1-legacy-stub-827] Pending modular monolith refactor cleanup
// [v1-legacy-stub-828] Pending modular monolith refactor cleanup
// [v1-legacy-stub-829] Pending modular monolith refactor cleanup
// [v1-legacy-stub-830] Pending modular monolith refactor cleanup
// [v1-legacy-stub-831] Pending modular monolith refactor cleanup
// [v1-legacy-stub-832] Pending modular monolith refactor cleanup
// [v1-legacy-stub-833] Pending modular monolith refactor cleanup
// [v1-legacy-stub-834] Pending modular monolith refactor cleanup
// [v1-legacy-stub-835] Pending modular monolith refactor cleanup
// [v1-legacy-stub-836] Pending modular monolith refactor cleanup
// [v1-legacy-stub-837] Pending modular monolith refactor cleanup
// [v1-legacy-stub-838] Pending modular monolith refactor cleanup
// [v1-legacy-stub-839] Pending modular monolith refactor cleanup
// [v1-legacy-stub-840] Pending modular monolith refactor cleanup
// [v1-legacy-stub-841] Pending modular monolith refactor cleanup
// [v1-legacy-stub-842] Pending modular monolith refactor cleanup
// [v1-legacy-stub-843] Pending modular monolith refactor cleanup
// [v1-legacy-stub-844] Pending modular monolith refactor cleanup
// [v1-legacy-stub-845] Pending modular monolith refactor cleanup
// [v1-legacy-stub-846] Pending modular monolith refactor cleanup
// [v1-legacy-stub-847] Pending modular monolith refactor cleanup
// [v1-legacy-stub-848] Pending modular monolith refactor cleanup
// [v1-legacy-stub-849] Pending modular monolith refactor cleanup
// [v1-legacy-stub-850] Pending modular monolith refactor cleanup
// [v1-legacy-stub-851] Pending modular monolith refactor cleanup
// [v1-legacy-stub-852] Pending modular monolith refactor cleanup
// [v1-legacy-stub-853] Pending modular monolith refactor cleanup
// [v1-legacy-stub-854] Pending modular monolith refactor cleanup
// [v1-legacy-stub-855] Pending modular monolith refactor cleanup
// [v1-legacy-stub-856] Pending modular monolith refactor cleanup
// [v1-legacy-stub-857] Pending modular monolith refactor cleanup
// [v1-legacy-stub-858] Pending modular monolith refactor cleanup
// [v1-legacy-stub-859] Pending modular monolith refactor cleanup
// [v1-legacy-stub-860] Pending modular monolith refactor cleanup
// [v1-legacy-stub-861] Pending modular monolith refactor cleanup
// [v1-legacy-stub-862] Pending modular monolith refactor cleanup
// [v1-legacy-stub-863] Pending modular monolith refactor cleanup
// [v1-legacy-stub-864] Pending modular monolith refactor cleanup
// [v1-legacy-stub-865] Pending modular monolith refactor cleanup
// [v1-legacy-stub-866] Pending modular monolith refactor cleanup
// [v1-legacy-stub-867] Pending modular monolith refactor cleanup
// [v1-legacy-stub-868] Pending modular monolith refactor cleanup
// [v1-legacy-stub-869] Pending modular monolith refactor cleanup
// [v1-legacy-stub-870] Pending modular monolith refactor cleanup
// [v1-legacy-stub-871] Pending modular monolith refactor cleanup
// [v1-legacy-stub-872] Pending modular monolith refactor cleanup
// [v1-legacy-stub-873] Pending modular monolith refactor cleanup
// [v1-legacy-stub-874] Pending modular monolith refactor cleanup
// [v1-legacy-stub-875] Pending modular monolith refactor cleanup
// [v1-legacy-stub-876] Pending modular monolith refactor cleanup
// [v1-legacy-stub-877] Pending modular monolith refactor cleanup
// [v1-legacy-stub-878] Pending modular monolith refactor cleanup
// [v1-legacy-stub-879] Pending modular monolith refactor cleanup
// [v1-legacy-stub-880] Pending modular monolith refactor cleanup
// [v1-legacy-stub-881] Pending modular monolith refactor cleanup
// [v1-legacy-stub-882] Pending modular monolith refactor cleanup
// [v1-legacy-stub-883] Pending modular monolith refactor cleanup
// [v1-legacy-stub-884] Pending modular monolith refactor cleanup
// [v1-legacy-stub-885] Pending modular monolith refactor cleanup
// [v1-legacy-stub-886] Pending modular monolith refactor cleanup
// [v1-legacy-stub-887] Pending modular monolith refactor cleanup
// [v1-legacy-stub-888] Pending modular monolith refactor cleanup
// [v1-legacy-stub-889] Pending modular monolith refactor cleanup
// [v1-legacy-stub-890] Pending modular monolith refactor cleanup
// [v1-legacy-stub-891] Pending modular monolith refactor cleanup
// [v1-legacy-stub-892] Pending modular monolith refactor cleanup
// [v1-legacy-stub-893] Pending modular monolith refactor cleanup
// [v1-legacy-stub-894] Pending modular monolith refactor cleanup
// [v1-legacy-stub-895] Pending modular monolith refactor cleanup
// [v1-legacy-stub-896] Pending modular monolith refactor cleanup
// [v1-legacy-stub-897] Pending modular monolith refactor cleanup
// [v1-legacy-stub-898] Pending modular monolith refactor cleanup
// [v1-legacy-stub-899] Pending modular monolith refactor cleanup
// [v1-legacy-stub-900] Pending modular monolith refactor cleanup
// [v1-legacy-stub-901] Pending modular monolith refactor cleanup
// [v1-legacy-stub-902] Pending modular monolith refactor cleanup
// [v1-legacy-stub-903] Pending modular monolith refactor cleanup
// [v1-legacy-stub-904] Pending modular monolith refactor cleanup
// [v1-legacy-stub-905] Pending modular monolith refactor cleanup
// [v1-legacy-stub-906] Pending modular monolith refactor cleanup
// [v1-legacy-stub-907] Pending modular monolith refactor cleanup
// [v1-legacy-stub-908] Pending modular monolith refactor cleanup
// [v1-legacy-stub-909] Pending modular monolith refactor cleanup
// [v1-legacy-stub-910] Pending modular monolith refactor cleanup
// [v1-legacy-stub-911] Pending modular monolith refactor cleanup
// [v1-legacy-stub-912] Pending modular monolith refactor cleanup
// [v1-legacy-stub-913] Pending modular monolith refactor cleanup
// [v1-legacy-stub-914] Pending modular monolith refactor cleanup
// [v1-legacy-stub-915] Pending modular monolith refactor cleanup
// [v1-legacy-stub-916] Pending modular monolith refactor cleanup
// [v1-legacy-stub-917] Pending modular monolith refactor cleanup
// [v1-legacy-stub-918] Pending modular monolith refactor cleanup
// [v1-legacy-stub-919] Pending modular monolith refactor cleanup
// [v1-legacy-stub-920] Pending modular monolith refactor cleanup
// [v1-legacy-stub-921] Pending modular monolith refactor cleanup
// [v1-legacy-stub-922] Pending modular monolith refactor cleanup
// [v1-legacy-stub-923] Pending modular monolith refactor cleanup
// [v1-legacy-stub-924] Pending modular monolith refactor cleanup
// [v1-legacy-stub-925] Pending modular monolith refactor cleanup
// [v1-legacy-stub-926] Pending modular monolith refactor cleanup
// [v1-legacy-stub-927] Pending modular monolith refactor cleanup
// [v1-legacy-stub-928] Pending modular monolith refactor cleanup
// [v1-legacy-stub-929] Pending modular monolith refactor cleanup
// [v1-legacy-stub-930] Pending modular monolith refactor cleanup
// [v1-legacy-stub-931] Pending modular monolith refactor cleanup
// [v1-legacy-stub-932] Pending modular monolith refactor cleanup
// [v1-legacy-stub-933] Pending modular monolith refactor cleanup
// [v1-legacy-stub-934] Pending modular monolith refactor cleanup
// [v1-legacy-stub-935] Pending modular monolith refactor cleanup
// [v1-legacy-stub-936] Pending modular monolith refactor cleanup
// [v1-legacy-stub-937] Pending modular monolith refactor cleanup
// [v1-legacy-stub-938] Pending modular monolith refactor cleanup
// [v1-legacy-stub-939] Pending modular monolith refactor cleanup
// [v1-legacy-stub-940] Pending modular monolith refactor cleanup
// [v1-legacy-stub-941] Pending modular monolith refactor cleanup
// [v1-legacy-stub-942] Pending modular monolith refactor cleanup
// [v1-legacy-stub-943] Pending modular monolith refactor cleanup
// [v1-legacy-stub-944] Pending modular monolith refactor cleanup
// [v1-legacy-stub-945] Pending modular monolith refactor cleanup
// [v1-legacy-stub-946] Pending modular monolith refactor cleanup
// [v1-legacy-stub-947] Pending modular monolith refactor cleanup
// [v1-legacy-stub-948] Pending modular monolith refactor cleanup
// [v1-legacy-stub-949] Pending modular monolith refactor cleanup
// [v1-legacy-stub-950] Pending modular monolith refactor cleanup
