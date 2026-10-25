using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using CineManagement.Data;
using CineManagement.Models;
using CineManagement.ViewModels;

namespace CineManagement.Controllers;

[Authorize(Roles = "Admin")]
public class ScreeningRoomController : Controller
{
    private readonly ApplicationDbContext _context;

    public ScreeningRoomController(ApplicationDbContext context)
    {
        _context = context;
    }

    // ── Index ─────────────────────────────────────────────────────────────
    public async Task<IActionResult> Index()
    {
        var rooms = await _context.ScreeningRooms
            .Include(r => r.Cinema)
            .Include(r => r.Seats)
            .Include(r => r.Showtimes)
            .OrderBy(r => r.RoomName)
            .ToListAsync();
        return View(rooms);
    }

    // ── Details (2D Matrix Grid Seat Map) ──────────────────────────────────
    public async Task<IActionResult> Details(int id)
    {
        var room = await _context.ScreeningRooms
            .Include(r => r.Cinema)
            .Include(r => r.Seats.OrderBy(s => s.GridRow).ThenBy(s => s.GridCol))
                .ThenInclude(s => s.SeatType)
            .FirstOrDefaultAsync(r => r.RoomId == id);

        if (room == null) return NotFound();

        ViewBag.SeatTypes = await _context.SeatTypes.OrderBy(st => st.SeatTypeId).ToListAsync();
        ViewBag.FutureShowtimesCount = await _context.Showtimes
            .CountAsync(s => s.RoomId == id && s.StartTime >= DateTime.UtcNow);

        return View(room);
    }

    // ── Visual Seat Layout Builder Studio ──────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> LayoutBuilder(int id)
    {
        var room = await _context.ScreeningRooms
            .Include(r => r.Cinema)
            .Include(r => r.Seats.OrderBy(s => s.GridRow).ThenBy(s => s.GridCol))
                .ThenInclude(s => s.SeatType)
            .FirstOrDefaultAsync(r => r.RoomId == id);

        if (room == null) return NotFound();

        ViewBag.SeatTypes = await _context.SeatTypes.OrderBy(st => st.SeatTypeId).ToListAsync();
        ViewBag.FutureShowtimesCount = await _context.Showtimes
            .CountAsync(s => s.RoomId == id && s.StartTime >= DateTime.UtcNow);

        return View(room);
    }

    // Sơ đồ phòng chiếu sử dụng DTOs từ CineManagement.Modules.Cinemas.DTOs

    // ── API Lưu Sơ đồ Phòng Chiếu Trực quan ──────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveSeatLayout([FromBody] SaveSeatLayoutRequest request)
    {
        if (request == null || request.RoomId <= 0)
            return Json(new { success = false, message = "Dữ liệu yêu cầu không hợp lệ." });

        if (request.TotalRows < 3 || request.TotalRows > 30 || request.TotalCols < 4 || request.TotalCols > 40)
            return Json(new { success = false, message = "Kích thước ma trận không hợp lệ (Hàng: 3-30, Cột: 4-40)." });

        var room = await _context.ScreeningRooms
            .Include(r => r.Seats)
            .FirstOrDefaultAsync(r => r.RoomId == request.RoomId);

        if (room == null)
            return Json(new { success = false, message = "Không tìm thấy phòng chiếu." });

        var seatTypesMap = await _context.SeatTypes.ToDictionaryAsync(st => st.SeatTypeId);
        var occupiedCoords = new HashSet<(int Row, int Col)>();

        // Phân tích danh sách hành lang ngang và dọc
        var aisleRowSet = (request.AisleRows ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var v) ? v : 0)
            .Where(v => v > 0)
            .ToHashSet();

        var aisleColSet = (request.AisleCols ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var v) ? v : 0)
            .Where(v => v > 0)
            .ToHashSet();

        foreach (var s in request.Seats)
        {
            if (s.GridRow < 1 || s.GridRow > request.TotalRows)
                return Json(new { success = false, message = $"Ghế {s.RowLabel}{s.SeatNumber} vượt quá giới hạn hàng (1-{request.TotalRows})." });

            if (s.GridCol < 1 || s.GridCol + s.ColSpan - 1 > request.TotalCols)
                return Json(new { success = false, message = $"Ghế {s.RowLabel}{s.SeatNumber} vượt quá giới hạn cột (1-{request.TotalCols})." });

            // 1. Chặn ghế đặt trên hàng hành lang ngang
            if (aisleRowSet.Contains(s.GridRow))
            {
                return Json(new
                {
                    success = false,
                    errorCode = "AISLE_ROW_COLLISION",
                    message = $"Ghế {s.RowLabel}{s.SeatNumber} không thể đặt trên hàng hành lang ngang {s.GridRow}!"
                });
            }

            if (!seatTypesMap.TryGetValue(s.SeatTypeId, out var seatType))
                return Json(new { success = false, message = $"Loại ghế ID {s.SeatTypeId} không tồn tại trong hệ thống." });

            for (int c = s.GridCol; c < s.GridCol + s.ColSpan; c++)
            {
                // 2. Thuật toán Aisle Guard: Chặn ghế (đặc biệt ghế đôi ColSpan=2) đè lên hành lang dọc
                if (aisleColSet.Contains(c))
                {
                    var seatDesc = s.ColSpan > 1 ? "Ghế đôi (Sweetbox)" : "Ghế";
                    return Json(new
                    {
                        success = false,
                        errorCode = "AISLE_GUARD_VIOLATION",
                        message = $"Vi phạm quy tắc an toàn hành lang: {seatDesc} {s.RowLabel}{s.SeatNumber} tại Hàng {s.GridRow} đè lên cột hành lang dọc tại cột {c}!",
                        details = new { gridRow = s.GridRow, gridCol = s.GridCol, colSpan = s.ColSpan, conflictAisleCol = c }
                    });
                }

                if (occupiedCoords.Contains((s.GridRow, c)))
                {
                    return Json(new { success = false, message = $"Phát hiện trùng lặp tọa độ tại Hàng {s.GridRow}, Cột {c}!" });
                }
                occupiedCoords.Add((s.GridRow, c));
            }
        }

        using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        try
        {
            room.TotalRows = request.TotalRows;
            room.TotalCols = request.TotalCols;
            room.AisleRows = request.AisleRows;
            room.AisleCols = request.AisleCols;
            _context.ScreeningRooms.Update(room);

            var oldSeats = room.Seats.ToList();
            var oldSeatIds = oldSeats.Select(s => s.SeatId).ToList();

            var seatsWithTickets = await _context.Tickets
                .Where(t => oldSeatIds.Contains(t.SeatId))
                .Select(t => t.SeatId)
                .Distinct()
                .ToListAsync();

            var seatsWithTicketsSet = new HashSet<int>(seatsWithTickets);

            var futureShowtimes = await _context.Showtimes
                .Where(s => s.RoomId == room.RoomId && s.StartTime >= DateTime.UtcNow)
                .Select(s => s.ShowtimeId)
                .ToListAsync();

            var existingSeatMap = oldSeats.ToDictionary(s => (s.GridRow, s.GridCol));
            var newSeatList = new List<Seat>();

            foreach (var s in request.Seats)
            {
                var seatType = seatTypesMap[s.SeatTypeId];
                var legacyType = seatType.Code switch
                {
                    "VIP" => SeatTypeEnum.VIP,
                    "COUPLE" => SeatTypeEnum.Couple,
                    _ => SeatTypeEnum.Standard
                };

                if (existingSeatMap.TryGetValue((s.GridRow, s.GridCol), out var existing))
                {
                    existing.RowLabel = s.RowLabel;
                    existing.SeatNumber = s.SeatNumber;
                    existing.SeatTypeId = s.SeatTypeId;
                    existing.SeatTypeLegacy = legacyType;
                    existing.IsActive = s.IsActive;
                    _context.Seats.Update(existing);
                    newSeatList.Add(existing);
                    existingSeatMap.Remove((s.GridRow, s.GridCol));
                }
                else
                {
                    var newSeat = new Seat
                    {
                        RoomId = room.RoomId,
                        RowLabel = s.RowLabel,
                        SeatNumber = s.SeatNumber,
                        GridRow = s.GridRow,
                        GridCol = s.GridCol,
                        SeatTypeId = s.SeatTypeId,
                        SeatTypeLegacy = legacyType,
                        IsActive = s.IsActive
                    };
                    _context.Seats.Add(newSeat);
                    newSeatList.Add(newSeat);
                }
            }

            foreach (var remaining in existingSeatMap.Values)
            {
                if (seatsWithTicketsSet.Contains(remaining.SeatId))
                {
                    remaining.IsActive = false;
                    _context.Seats.Update(remaining);
                }
                else
                {
                    var unusedShowtimeSeats = await _context.ShowtimeSeats
                        .Where(ss => ss.SeatId == remaining.SeatId && ss.Status == ShowtimeSeatStatus.Available)
                        .ToListAsync();
                    _context.ShowtimeSeats.RemoveRange(unusedShowtimeSeats);
                    _context.Seats.Remove(remaining);
                }
            }

            await _context.SaveChangesAsync();

            if (futureShowtimes.Any())
            {
                var allActiveSeats = await _context.Seats
                    .Where(s => s.RoomId == room.RoomId && s.IsActive)
                    .ToListAsync();

                foreach (var showtimeId in futureShowtimes)
                {
                    var existingShowtimeSeats = await _context.ShowtimeSeats
                        .Where(ss => ss.ShowtimeId == showtimeId)
                        .Select(ss => ss.SeatId)
                        .ToListAsync();

                    var existingSet = new HashSet<int>(existingShowtimeSeats);
                    var missingSeats = allActiveSeats.Where(s => !existingSet.Contains(s.SeatId)).ToList();

                    foreach (var ms in missingSeats)
                    {
                        _context.ShowtimeSeats.Add(new ShowtimeSeat
                        {
                            ShowtimeId = showtimeId,
                            SeatId = ms.SeatId,
                            Status = ShowtimeSeatStatus.Available,
                            Version = 1
                        });
                    }
                }
                await _context.SaveChangesAsync();
            }

            await transaction.CommitAsync();

            return Json(new
            {
                success = true,
                message = $"✅ Lưu sơ đồ phòng \"{room.RoomName}\" thành công với {request.Seats.Count} ghế!",
                totalSeats = request.Seats.Count,
                capacity = room.Capacity
            });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            return Json(new { success = false, message = $"Lỗi khi lưu sơ đồ: {ex.Message}" });
        }
    }

    // ── Toggle Seat Maintenance (AJAX) ────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleSeatMaintenance(int seatId)
    {
        var seat = await _context.Seats.Include(s => s.SeatType).FirstOrDefaultAsync(s => s.SeatId == seatId);
        if (seat == null)
            return Json(new { success = false, message = "Không tìm thấy thông tin ghế." });

        seat.IsActive = !seat.IsActive;
        await _context.SaveChangesAsync();

        return Json(new
        {
            success = true,
            seatId = seat.SeatId,
            isActive = seat.IsActive,
            seatCode = seat.SeatCode,
            message = seat.IsActive 
                ? $"Ghế {seat.SeatCode} đã được kích hoạt lại sẵn sàng bán vé." 
                : $"Ghế {seat.SeatCode} đã chuyển sang chế độ BẢO TRÌ (tạm ngừng bán vé)."
        });
    }

    // ── Seat Types Configuration ──────────────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> SeatTypes()
    {
        var types = await _context.SeatTypes
            .Include(st => st.Seats)
            .OrderBy(st => st.SeatTypeId)
            .ToListAsync();
        return View(types);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateSeatType(int seatTypeId, string name, decimal surcharge, string colorCode, string? description)
    {
        var type = await _context.SeatTypes.FindAsync(seatTypeId);
        if (type == null) return NotFound();

        if (string.IsNullOrWhiteSpace(name))
        {
            TempData["Error"] = "Tên loại ghế không được để trống.";
            return RedirectToAction(nameof(SeatTypes));
        }

        type.Name = name.Trim();
        type.Surcharge = surcharge >= 0 ? surcharge : type.Surcharge;
        type.ColorCode = !string.IsNullOrWhiteSpace(colorCode) ? colorCode.Trim() : type.ColorCode;
        type.Description = description?.Trim();

        await _context.SaveChangesAsync();
        TempData["Success"] = $"Cập nhật loại ghế \"{type.Name}\" thành công!";
        return RedirectToAction(nameof(SeatTypes));
    }

    // ── Create ────────────────────────────────────────────────────────────
    [HttpGet]
    public IActionResult Create() => View(new ScreeningRoomFormViewModel());

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(ScreeningRoomFormViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var room = new ScreeningRoom
        {
            RoomName    = model.RoomName,
            RoomType    = model.RoomType,
            TotalRows   = model.Rows > 0 ? model.Rows : 10,
            TotalCols   = model.SeatsPerRow > 0 ? model.SeatsPerRow : 16,
            Description = model.Description,
            IsActive    = model.IsActive
        };
        _context.ScreeningRooms.Add(room);
        await _context.SaveChangesAsync();

        // Auto-generate seats with 2D grid
        await GenerateSeatsAsync(room);

        TempData["Success"] = $"Tạo phòng \"{room.RoomName}\" thành công với {room.Capacity} ghế!";
        return RedirectToAction(nameof(Index));
    }

    // ── Edit ──────────────────────────────────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var room = await _context.ScreeningRooms.FindAsync(id);
        if (room == null) return NotFound();

        return View(new ScreeningRoomFormViewModel
        {
            RoomId      = room.RoomId,
            RoomName    = room.RoomName,
            RoomType    = room.RoomType,
            Rows        = room.TotalRows,
            SeatsPerRow = room.TotalCols,
            Description = room.Description,
            IsActive    = room.IsActive
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, ScreeningRoomFormViewModel model)
    {
        if (id != model.RoomId) return BadRequest();
        if (!ModelState.IsValid) return View(model);

        var room = await _context.ScreeningRooms.FindAsync(id);
        if (room == null) return NotFound();

        bool layoutChanged = room.TotalRows != model.Rows || room.TotalCols != model.SeatsPerRow;

        room.RoomName    = model.RoomName;
        room.RoomType    = model.RoomType;
        room.TotalRows   = model.Rows;
        room.TotalCols   = model.SeatsPerRow;
        room.Description = model.Description;
        room.IsActive    = model.IsActive;

        _context.Update(room);
        await _context.SaveChangesAsync();

        // Regenerate seats if layout changed
        if (layoutChanged)
        {
            var oldSeats = _context.Seats.Where(s => s.RoomId == id);
            _context.Seats.RemoveRange(oldSeats);
            await _context.SaveChangesAsync();
            await GenerateSeatsAsync(room);
            TempData["Success"] = $"Cập nhật phòng \"{room.RoomName}\" thành công. Sơ đồ 2D lưới đã được tạo lại!";
        }
        else
        {
            TempData["Success"] = $"Cập nhật phòng \"{room.RoomName}\" thành công!";
        }

        return RedirectToAction(nameof(Index));
    }

    // ── Delete (soft) ─────────────────────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var room = await _context.ScreeningRooms.FindAsync(id);
        if (room == null) return NotFound();

        room.IsActive = false;
        _context.Update(room);
        await _context.SaveChangesAsync();

        TempData["Success"] = $"Đã vô hiệu hóa phòng \"{room.RoomName}\"!";
        return RedirectToAction(nameof(Index));
    }

    // ── Helper: Generate seats with 2D Grid aisles & types (Non-overflowing) ──
    private async Task GenerateSeatsAsync(ScreeningRoom room)
    {
        var standardType = await _context.SeatTypes.FirstOrDefaultAsync(st => st.Code == "STANDARD");
        var vipType = await _context.SeatTypes.FirstOrDefaultAsync(st => st.Code == "VIP");
        var coupleType = await _context.SeatTypes.FirstOrDefaultAsync(st => st.Code == "COUPLE");

        int totalRows = room.TotalRows > 0 ? room.TotalRows : 10;
        int totalCols = room.TotalCols > 0 ? room.TotalCols : 16;

        room.TotalRows = totalRows;
        room.TotalCols = totalCols;

        var seats = new List<Seat>();
        var horizontalAisles = new HashSet<int>();
        var verticalAisles = new HashSet<int>();

        // Cấu hình đa hành lang mẫu theo kích thước phòng
        if (totalRows >= 6) horizontalAisles.Add(4);
        if (totalCols >= 10) verticalAisles.Add(4);
        if (totalCols >= 14) verticalAisles.Add(totalCols - 3);

        // Phân tách các block cột độc lập ngăn cách bởi hành lang dọc
        var colBlocks = GetColumnBlocks(totalCols, verticalAisles);

        int rowCharIndex = 0;
        for (int r = 1; r <= totalRows; r++)
        {
            if (horizontalAisles.Contains(r)) continue; // Bỏ qua hàng hành lang ngang

            char rowLetter = (char)('A' + (rowCharIndex++));
            if (rowLetter == 'I') rowLetter = 'J';
            if (rowLetter == 'O') rowLetter = 'P';

            if (r == totalRows && coupleType != null)
            {
                // Hàng cuối: Ghế Couple (ColSpan = 2) xếp gọn trong từng block, TUYỆT ĐỐI không lấn hành lang
                int coupleSeatNum = 1;
                foreach (var block in colBlocks)
                {
                    for (int c = block.StartCol; c + 1 <= block.EndCol; c += 2)
                    {
                        seats.Add(new Seat
                        {
                            RoomId = room.RoomId,
                            RowLabel = rowLetter.ToString(),
                            SeatNumber = coupleSeatNum++,
                            GridRow = r,
                            GridCol = c,
                            SeatTypeId = coupleType.SeatTypeId,
                            SeatTypeLegacy = SeatTypeEnum.Couple,
                            IsActive = true
                        });
                    }
                }
            }
            else
            {
                // Ghế Standard / VIP
                bool isVip = r > (totalRows / 2);
                var currentType = isVip ? vipType : standardType;
                var currentTypeEnum = isVip ? SeatTypeEnum.VIP : SeatTypeEnum.Standard;
                int seatNum = 1;

                foreach (var block in colBlocks)
                {
                    for (int c = block.StartCol; c <= block.EndCol; c++)
                    {
                        seats.Add(new Seat
                        {
                            RoomId = room.RoomId,
                            RowLabel = rowLetter.ToString(),
                            SeatNumber = seatNum++,
                            GridRow = r,
                            GridCol = c,
                            SeatTypeId = currentType?.SeatTypeId,
                            SeatTypeLegacy = currentTypeEnum,
                            IsActive = true
                        });
                    }
                }
            }
        }

        _context.Seats.AddRange(seats);
        await _context.SaveChangesAsync();
    }

    public static List<(int StartCol, int EndCol)> GetColumnBlocks(int totalCols, HashSet<int> verticalAisles)
    {
        var blocks = new List<(int StartCol, int EndCol)>();
        int? blockStart = null;

        for (int c = 1; c <= totalCols; c++)
        {
            bool isAisle = verticalAisles.Contains(c);
            if (!isAisle)
            {
                if (!blockStart.HasValue) blockStart = c;
            }
            else
            {
                if (blockStart.HasValue)
                {
                    blocks.Add((blockStart.Value, c - 1));
                    blockStart = null;
                }
            }
        }

        if (blockStart.HasValue)
        {
            blocks.Add((blockStart.Value, totalCols));
        }

        return blocks;
    }
}
// [v1-seat-stub-001] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-002] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-003] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-004] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-005] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-006] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-007] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-008] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-009] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-010] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-011] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-012] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-013] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-014] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-015] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-016] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-017] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-018] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-019] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-020] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-021] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-022] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-023] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-024] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-025] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-026] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-027] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-028] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-029] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-030] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-031] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-032] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-033] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-034] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-035] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-036] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-037] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-038] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-039] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-040] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-041] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-042] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-043] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-044] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-045] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-046] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-047] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-048] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-049] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-050] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-051] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-052] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-053] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-054] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-055] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-056] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-057] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-058] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-059] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-060] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-061] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-062] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-063] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-064] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-065] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-066] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-067] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-068] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-069] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-070] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-071] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-072] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-073] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-074] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-075] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-076] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-077] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-078] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-079] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-080] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-081] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-082] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-083] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-084] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-085] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-086] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-087] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-088] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-089] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-090] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-091] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-092] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-093] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-094] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-095] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-096] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-097] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-098] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-099] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-100] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-101] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-102] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-103] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-104] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-105] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-106] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-107] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-108] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-109] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-110] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-111] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-112] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-113] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-114] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-115] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-116] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-117] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-118] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-119] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-120] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-121] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-122] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-123] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-124] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-125] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-126] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-127] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-128] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-129] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-130] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-131] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-132] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-133] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-134] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-135] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-136] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-137] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-138] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-139] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-140] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-141] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-142] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-143] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-144] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-145] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-146] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-147] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-148] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-149] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-150] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-151] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-152] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-153] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-154] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-155] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-156] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-157] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-158] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-159] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-160] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-161] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-162] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-163] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-164] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-165] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-166] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-167] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-168] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-169] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-170] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-171] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-172] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-173] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-174] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-175] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-176] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-177] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-178] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-179] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-180] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-181] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-182] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-183] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-184] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-185] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-186] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-187] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-188] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-189] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-190] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-191] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-192] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-193] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-194] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-195] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-196] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-197] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-198] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-199] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-200] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-201] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-202] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-203] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-204] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-205] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-206] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-207] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-208] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-209] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-210] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-211] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-212] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-213] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-214] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-215] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-216] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-217] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-218] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-219] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-220] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-221] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-222] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-223] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-224] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-225] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-226] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-227] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-228] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-229] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-230] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-231] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-232] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-233] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-234] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-235] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-236] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-237] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-238] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-239] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-240] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-241] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-242] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-243] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-244] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-245] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-246] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-247] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-248] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-249] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-250] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-251] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-252] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-253] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-254] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-255] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-256] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-257] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-258] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-259] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-260] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-261] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-262] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-263] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-264] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-265] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-266] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-267] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-268] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-269] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-270] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-271] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-272] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-273] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-274] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-275] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-276] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-277] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-278] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-279] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-280] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-281] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-282] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-283] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-284] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-285] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-286] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-287] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-288] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-289] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-290] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-291] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-292] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-293] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-294] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-295] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-296] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-297] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-298] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-299] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-300] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-301] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-302] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-303] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-304] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-305] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-306] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-307] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-308] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-309] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-310] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-311] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-312] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-313] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-314] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-315] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-316] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-317] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-318] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-319] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-320] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-321] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-322] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-323] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-324] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-325] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-326] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-327] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-328] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-329] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-330] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-331] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-332] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-333] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-334] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-335] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-336] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-337] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-338] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-339] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-340] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-341] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-342] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-343] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-344] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-345] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-346] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-347] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-348] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-349] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-350] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-351] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-352] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-353] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-354] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-355] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-356] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-357] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-358] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-359] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-360] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-361] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-362] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-363] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-364] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-365] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-366] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-367] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-368] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-369] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-370] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-371] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-372] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-373] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-374] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-375] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-376] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-377] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-378] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-379] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-380] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-381] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-382] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-383] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-384] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-385] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-386] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-387] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-388] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-389] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-390] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-391] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-392] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-393] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-394] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-395] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-396] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-397] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-398] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-399] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-400] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-401] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-402] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-403] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-404] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-405] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-406] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-407] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-408] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-409] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-410] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-411] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-412] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-413] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-414] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-415] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-416] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-417] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-418] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-419] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-420] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-421] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-422] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-423] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-424] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-425] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-426] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-427] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-428] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-429] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-430] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-431] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-432] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-433] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-434] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-435] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-436] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-437] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-438] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-439] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-440] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-441] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-442] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-443] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-444] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-445] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-446] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-447] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-448] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-449] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-450] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-451] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-452] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-453] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-454] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-455] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-456] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-457] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-458] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-459] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-460] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-461] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-462] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-463] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-464] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-465] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-466] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-467] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-468] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-469] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-470] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-471] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-472] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-473] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-474] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-475] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-476] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-477] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-478] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-479] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-480] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-481] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-482] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-483] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-484] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-485] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-486] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-487] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-488] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-489] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-490] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-491] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-492] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-493] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-494] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-495] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-496] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-497] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-498] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-499] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-500] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-501] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-502] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-503] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-504] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-505] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-506] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-507] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-508] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-509] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-510] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-511] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-512] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-513] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-514] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-515] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-516] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-517] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-518] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-519] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-520] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-521] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-522] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-523] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-524] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-525] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-526] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-527] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-528] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-529] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-530] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-531] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-532] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-533] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-534] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-535] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-536] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-537] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-538] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-539] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-540] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-541] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-542] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-543] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-544] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-545] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-546] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-547] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-548] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-549] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-550] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-551] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-552] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-553] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-554] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-555] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-556] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-557] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-558] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-559] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-560] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-561] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-562] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-563] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-564] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-565] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-566] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-567] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-568] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-569] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-570] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-571] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-572] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-573] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-574] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-575] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-576] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-577] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-578] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-579] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-580] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-581] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-582] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-583] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-584] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-585] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-586] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-587] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-588] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-589] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-590] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-591] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-592] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-593] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-594] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-595] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-596] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-597] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-598] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-599] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-600] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-601] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-602] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-603] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-604] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-605] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-606] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-607] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-608] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-609] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-610] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-611] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-612] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-613] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-614] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-615] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-616] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-617] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-618] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-619] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-620] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-621] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-622] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-623] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-624] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-625] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-626] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-627] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-628] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-629] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-630] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-631] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-632] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-633] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-634] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-635] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-636] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-637] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-638] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-639] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-640] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-641] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-642] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-643] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-644] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-645] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-646] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-647] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-648] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-649] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-650] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-651] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-652] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-653] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-654] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-655] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-656] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-657] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-658] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-659] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-660] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-661] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-662] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-663] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-664] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-665] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-666] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-667] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-668] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-669] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-670] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-671] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-672] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-673] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-674] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-675] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-676] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-677] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-678] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-679] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-680] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-681] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-682] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-683] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-684] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-685] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-686] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-687] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-688] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-689] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-690] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-691] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-692] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-693] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-694] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-695] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-696] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-697] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-698] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-699] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-700] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-701] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-702] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-703] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-704] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-705] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-706] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-707] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-708] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-709] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-710] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-711] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-712] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-713] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-714] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-715] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-716] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-717] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-718] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-719] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-720] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-721] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-722] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-723] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-724] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-725] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-726] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-727] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-728] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-729] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-730] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-731] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-732] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-733] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-734] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-735] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-736] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-737] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-738] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-739] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-740] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-741] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-742] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-743] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-744] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-745] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-746] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-747] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-748] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-749] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-750] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-751] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-752] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-753] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-754] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-755] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-756] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-757] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-758] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-759] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-760] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-761] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-762] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-763] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-764] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-765] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-766] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-767] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-768] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-769] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-770] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-771] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-772] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-773] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-774] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-775] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-776] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-777] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-778] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-779] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-780] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-781] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-782] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-783] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-784] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-785] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-786] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-787] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-788] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-789] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-790] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-791] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-792] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-793] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-794] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-795] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-796] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-797] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-798] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-799] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-800] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-801] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-802] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-803] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-804] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-805] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-806] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-807] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-808] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-809] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-810] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-811] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-812] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-813] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-814] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-815] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-816] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-817] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-818] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-819] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-820] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-821] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-822] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-823] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-824] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-825] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-826] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-827] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-828] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-829] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-830] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-831] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-832] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-833] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-834] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-835] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-836] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-837] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-838] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-839] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-840] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-841] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-842] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-843] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-844] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-845] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-846] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-847] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-848] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-849] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-850] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-851] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-852] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-853] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-854] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-855] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-856] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-857] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-858] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-859] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-860] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-861] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-862] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-863] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-864] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-865] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-866] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-867] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-868] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-869] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-870] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-871] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-872] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-873] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-874] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-875] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-876] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-877] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-878] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-879] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-880] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-881] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-882] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-883] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-884] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-885] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-886] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-887] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-888] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-889] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-890] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-891] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-892] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-893] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-894] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-895] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-896] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-897] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-898] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-899] Legacy seat layout helper scheduled for cleanup
// [v1-seat-stub-900] Legacy seat layout helper scheduled for cleanup
