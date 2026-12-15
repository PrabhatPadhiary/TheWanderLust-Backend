using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;
using TheWanderLustWebAPI.Models.Dtos;
using TheWanderLustWebAPI.Services;

namespace TheWanderLustWebAPI.Controllers
{
    /// <summary>
    /// A trip's expenses, and who owes whom.
    ///
    /// Every expense has one payer and is split one of three ways: equally
    /// between the people in <c>splitWith</c> (everyone on the trip when it was
    /// added, unless some were left out), by each person's own amount, or by
    /// percent. Repayments are settlements, which only move balances and never
    /// count as spending.
    /// </summary>
    [ApiController]
    [Route("api/trips/{tripId}/expenses")]
    [Authorize]
    public class TripExpensesController : ControllerBase
    {
        private readonly AppDbContext _dbContext;
        private readonly NotificationSender _sender;
        private readonly ILogger<TripExpensesController> _logger;

        public TripExpensesController(AppDbContext dbContext, NotificationSender sender,
            ILogger<TripExpensesController> logger)
        {
            _dbContext = dbContext;
            _sender = sender;
            _logger = logger;
        }

        // Just for the balance maths (NetFor): nothing gets sent.
        private TripExpensesController(AppDbContext dbContext)
        {
            _dbContext = dbContext;
            _sender = null!;
            _logger = null!;
        }

        // GET api/trips/{tripId}/expenses
        [HttpGet]
        public async Task<IActionResult> GetAll(Guid tripId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");

            // All roles (owner, member, viewer) can view expenses
            var expenses = await _dbContext.TripExpenses
                .Where(e => e.TripId == tripId)
                .OrderBy(e => e.Date)
                .ToListAsync();
            var memberIds = await CurrentMemberIds(tripId);
            var names = await NamesFor(expenses.Select(e => e.PaidByMemberId));

            return Ok(expenses.Select(e => ToDto(e, memberIds, names)));
        }

        // GET api/trips/{tripId}/expenses/{id}
        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetById(Guid tripId, Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");

            var expense = await _dbContext.TripExpenses
                .FirstOrDefaultAsync(e => e.TripId == tripId && e.Id == id);

            if (expense == null)
                return NotFound("Expense not found.");

            var names = await NamesFor(new[] { expense.PaidByMemberId });
            return Ok(ToDto(expense, await CurrentMemberIds(tripId), names));
        }

        // POST api/trips/{tripId}/expenses
        [HttpPost]
        public async Task<IActionResult> Create(Guid tripId, [FromBody] CreateTripExpenseDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto?.Title))
                return BadRequest("Title is required.");

            if (dto.Amount <= 0)
                return BadRequest("Amount must be greater than zero.");

            if (string.IsNullOrWhiteSpace(dto.PaidByMemberId))
                return BadRequest("PaidByMemberId is required.");

            if (string.IsNullOrWhiteSpace(dto.PaidByName))
                return BadRequest("PaidByName is required.");

            if (!Enum.TryParse<ExpenseCategory>(dto.Category, ignoreCase: true, out var category))
                return BadRequest("Invalid category. Must be one of: stay, food, activity, transport, other.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var memberIds = await CurrentMemberIds(tripId);
            if (!Guid.TryParse(dto.PaidByMemberId, out var payerId) || !memberIds.Contains(payerId))
                return BadRequest("Whoever paid has to be on the trip.");

            // Nobody chosen (or an older app that doesn't send it): equally,
            // between everyone on the trip right now. Stored as a list, so
            // people who join later don't end up sharing it.
            var (split, splitError) = ReadSplit(dto.SplitMode, dto.SplitWith, dto.SplitValues,
                Math.Round(dto.Amount, 2), memberIds.Contains, memberIds.ToList());
            if (splitError != null)
                return BadRequest(splitError);

            var expense = new TripExpense
            {
                Id = Guid.NewGuid(),
                TripId = tripId,
                Title = dto.Title.Trim(),
                Amount = Math.Round(dto.Amount, 2),
                Category = category,
                Date = dto.Date.ToUniversalTime(),
                PaidByMemberId = payerId.ToString(),
                PaidByName = dto.PaidByName,
                Notes = dto.Notes,
                CreatedByUserId = userId.Value,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            ApplySplit(expense, split!);
            _dbContext.TripExpenses.Add(expense);
            await _dbContext.SaveChangesAsync();

            var names = await NamesFor(new[] { expense.PaidByMemberId });
            return Ok(ToDto(expense, memberIds, names));
        }

        // PUT api/trips/{tripId}/expenses/{id}
        [HttpPut("{id:guid}")]
        public async Task<IActionResult> Update(Guid tripId, Guid id, [FromBody] UpdateTripExpenseDto dto)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var expense = await _dbContext.TripExpenses
                .FirstOrDefaultAsync(e => e.TripId == tripId && e.Id == id);

            if (expense == null)
                return NotFound("Expense not found.");

            if (!CanChange(expense, role, userId.Value))
                return Forbid();
            var payerBefore = expense.PaidByMemberId;

            var memberIds = await CurrentMemberIds(tripId);

            if (!string.IsNullOrWhiteSpace(dto.Title))
                expense.Title = dto.Title.Trim();

            if (dto.Amount.HasValue)
            {
                if (dto.Amount.Value <= 0)
                    return BadRequest("Amount must be greater than zero.");
                expense.Amount = Math.Round(dto.Amount.Value, 2);
            }

            if (!string.IsNullOrWhiteSpace(dto.Category))
            {
                if (!Enum.TryParse<ExpenseCategory>(dto.Category, ignoreCase: true, out var category))
                    return BadRequest("Invalid category. Must be one of: stay, food, activity, transport, other.");
                expense.Category = category;
            }

            if (dto.Date.HasValue)
                expense.Date = dto.Date.Value.ToUniversalTime();

            if (!string.IsNullOrWhiteSpace(dto.PaidByMemberId) && dto.PaidByMemberId != expense.PaidByMemberId)
            {
                if (!Guid.TryParse(dto.PaidByMemberId, out var payerId) || !memberIds.Contains(payerId))
                    return BadRequest("Whoever paid has to be on the trip.");
                expense.PaidByMemberId = payerId.ToString();
            }

            if (!string.IsNullOrWhiteSpace(dto.PaidByName))
                expense.PaidByName = dto.PaidByName;

            if (dto.Notes != null)
                expense.Notes = dto.Notes;

            // Left out (older apps): unchanged. People who have since left can
            // stay on an expense they were already sharing.
            if (dto.SplitMode != null || dto.SplitWith is { Count: > 0 })
            {
                var already = ParseIds(expense.SplitWith) ?? new List<Guid>();
                var (split, splitError) = ReadSplit(dto.SplitMode, dto.SplitWith, dto.SplitValues,
                    expense.Amount, id => memberIds.Contains(id) || already.Contains(id), memberIds.ToList());
                if (splitError != null)
                    return BadRequest(splitError);
                ApplySplit(expense, split!);
            }
            // (An older app changing only the total of an expense split by
            // amounts: those no longer add up, so SharesOf scales them to the
            // new total until it's split again.)

            expense.UpdatedAt = DateTime.UtcNow;

            await _dbContext.SaveChangesAsync();

            // Whoever paid hears about it when someone else changes their
            // expense (both payers, if the payer was changed).
            await TellPayers(tripId, userId.Value, new[] { payerBefore, expense.PaidByMemberId },
                "edited", expense, targetId: expense.Id);

            var names = await NamesFor(new[] { expense.PaidByMemberId });
            return Ok(ToDto(expense, memberIds, names));
        }

        // DELETE api/trips/{tripId}/expenses/{id}
        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> Delete(Guid tripId, Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var expense = await _dbContext.TripExpenses
                .FirstOrDefaultAsync(e => e.TripId == tripId && e.Id == id);

            if (expense == null)
                return NotFound("Expense not found.");

            if (!CanChange(expense, role, userId.Value))
                return Forbid();

            _dbContext.TripExpenses.Remove(expense);
            await _dbContext.SaveChangesAsync();

            await TellPayers(tripId, userId.Value, new[] { expense.PaidByMemberId }, "deleted", expense, targetId: null);

            return Ok(new { message = "Expense deleted." });
        }

        // ── Balances ────────────────────────────────────────────────────────

        // GET api/trips/{tripId}/expenses/balances
        /// <summary>
        /// Each person's net balance (positive: they're owed; negative: they
        /// owe), the fewest payments that would settle everyone up, and the
        /// repayments recorded so far.
        /// </summary>
        [HttpGet("balances")]
        public async Task<IActionResult> GetBalances(Guid tripId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            if (await GetMemberRole(tripId, userId.Value) == null)
                return NotFound("Trip not found.");

            return Ok(await BuildBalances(tripId));
        }

        // POST api/trips/{tripId}/expenses/settlements
        /// <summary>"I paid Arjun back": either of the two people (or the trip's owner) can record it.</summary>
        [HttpPost("settlements")]
        public async Task<IActionResult> Settle(Guid tripId, [FromBody] CreateTripSettlementDto dto)
        {
            if (dto == null || dto.Amount <= 0)
                return BadRequest("Amount must be greater than zero.");
            if (dto.FromUserId == dto.ToUserId)
                return BadRequest("Pick two different people.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && userId != dto.FromUserId && userId != dto.ToUserId)
                return Forbid();

            // Both have to be part of this trip's money: on it now, or still in
            // its balances after leaving.
            var before = await BuildBalances(tripId);
            var known = before.People.Select(p => p.UserId).ToHashSet();
            if (!known.Contains(dto.FromUserId) || !known.Contains(dto.ToUserId))
                return BadRequest("Both people have to be on the trip.");

            var settlement = new TripSettlement
            {
                Id = Guid.NewGuid(),
                TripId = tripId,
                FromUserId = dto.FromUserId,
                ToUserId = dto.ToUserId,
                Amount = Math.Round(dto.Amount, 2),
                Date = (dto.Date ?? DateTime.UtcNow).ToUniversalTime(),
                CreatedByUserId = userId.Value,
                CreatedAt = DateTime.UtcNow,
            };
            _dbContext.TripSettlements.Add(settlement);
            await _dbContext.SaveChangesAsync();

            return Ok(await BuildBalances(tripId));
        }

        // DELETE api/trips/{tripId}/expenses/settlements/{settlementId}
        /// <summary>Undo a repayment: whoever recorded it, either person in it, or the owner.</summary>
        [HttpDelete("settlements/{settlementId:guid}")]
        public async Task<IActionResult> DeleteSettlement(Guid tripId, Guid settlementId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");

            var settlement = await _dbContext.TripSettlements
                .FirstOrDefaultAsync(s => s.TripId == tripId && s.Id == settlementId);
            if (settlement == null)
                return NotFound("That repayment no longer exists.");

            if (role != "owner"
                && userId != settlement.CreatedByUserId
                && userId != settlement.FromUserId
                && userId != settlement.ToUserId)
                return Forbid();

            _dbContext.TripSettlements.Remove(settlement);
            await _dbContext.SaveChangesAsync();

            return Ok(await BuildBalances(tripId));
        }

        public record BalancePerson(Guid UserId, string Name, string? PhotoUrl, string? UpiId, bool OnTrip, decimal Paid, decimal Share, decimal Net);
        public record BalanceTransfer(Guid FromUserId, Guid ToUserId, decimal Amount);
        public record BalancesResult(List<BalancePerson> People, List<BalanceTransfer> Transfers, List<object> Settlements);

        private async Task<BalancesResult> BuildBalances(Guid tripId)
        {
            var memberIds = await CurrentMemberIds(tripId);
            var expenses = await _dbContext.TripExpenses
                .Where(e => e.TripId == tripId)
                .Select(e => new { e.Amount, e.PaidByMemberId, e.SplitWith, e.SplitMode, e.SplitValues })
                .ToListAsync();
            var settlements = await _dbContext.TripSettlements
                .Where(s => s.TripId == tripId)
                .OrderByDescending(s => s.Date).ThenByDescending(s => s.CreatedAt)
                .ToListAsync();

            var paid = new Dictionary<Guid, decimal>();
            var share = new Dictionary<Guid, decimal>();
            void Add(Dictionary<Guid, decimal> d, Guid id, decimal v) => d[id] = d.GetValueOrDefault(id) + v;

            foreach (var e in expenses)
            {
                if (!Guid.TryParse(e.PaidByMemberId, out var payer)) continue;
                Add(paid, payer, e.Amount);
                foreach (var (id, part) in SharesOf(e.Amount, e.SplitWith, e.SplitMode, e.SplitValues, payer, memberIds))
                    Add(share, id, part);
            }
            // A repayment from A to B: A has now put in more, B has taken it back.
            foreach (var s in settlements)
            {
                Add(paid, s.FromUserId, s.Amount);
                Add(share, s.ToUserId, s.Amount);
            }

            // Everyone on the trip, plus anyone who left with money still in it.
            var ids = memberIds
                .Concat(paid.Keys).Concat(share.Keys)
                .Distinct()
                .ToList();
            var users = await _dbContext.Users
                .Where(u => ids.Contains(u.Id))
                .Select(u => new { u.Id, u.Name, u.PhotoUrl, u.UpiId })
                .ToDictionaryAsync(u => u.Id);

            var people = ids
                .Select(id =>
                {
                    var p = paid.GetValueOrDefault(id);
                    var sh = share.GetValueOrDefault(id);
                    users.TryGetValue(id, out var u);
                    // The UPI ID only for people still on the trip (so friends can pay them back).
                    return new BalancePerson(id, u?.Name ?? "Former traveller", u?.PhotoUrl,
                        memberIds.Contains(id) ? u?.UpiId : null,
                        memberIds.Contains(id), p, sh, p - sh);
                })
                .Where(p => p.OnTrip || p.Net != 0)
                .OrderByDescending(p => p.Net)
                .ToList();

            return new BalancesResult(
                people,
                SimplifyDebts(people.ToDictionary(p => p.UserId, p => p.Net)),
                settlements.Select(s => (object)new
                {
                    s.Id,
                    s.FromUserId,
                    s.ToUserId,
                    s.Amount,
                    s.Date,
                    s.CreatedByUserId,
                    s.CreatedAt,
                }).ToList());
        }

        /// <summary>
        /// Equal parts to the cent; the leftover cents go one each to the first
        /// people (by id, so everyone's screen agrees). ₹100 / 3 = 33.34, 33.33, 33.33.
        /// </summary>
        public static IEnumerable<(Guid Id, decimal Part)> SplitEqually(decimal amount, List<Guid> people)
        {
            var cents = (long)Math.Round(amount * 100m);
            var n = people.Count;
            var baseCents = cents / n;
            var extra = cents - baseCents * n;
            var i = 0;
            foreach (var id in people.OrderBy(p => p))
            {
                yield return (id, (baseCents + (i < extra ? 1 : 0)) / 100m);
                i++;
            }
        }

        /// <summary>
        /// Each person's part of an expense, to the cent, always adding up to
        /// the amount. Amounts and percents are shared out in proportion (so an
        /// expense whose total changed later still adds up); leftover cents go
        /// to the largest remainders, then by id, so every screen agrees.
        /// </summary>
        public static List<(Guid Id, decimal Part)> SharesOf(decimal amount, string? splitWith, string? mode,
            string? valuesJson, Guid payer, HashSet<Guid> memberIds)
        {
            if (mode is "amount" or "percent")
            {
                var weights = ParseValues(valuesJson).Where(v => v.Value > 0).ToList();
                if (weights.Count > 0)
                    return Allocate(amount, weights.Select(v => (v.UserId, v.Value)).ToList());
            }
            var split = ParseIds(splitWith) ?? memberIds.ToList();
            if (split.Count == 0) split = new List<Guid> { payer };
            return SplitEqually(amount, split).ToList();
        }

        public static List<(Guid Id, decimal Part)> Allocate(decimal amount, List<(Guid Id, decimal Weight)> weights)
        {
            var cents = (long)Math.Round(amount * 100m);
            var total = weights.Sum(w => w.Weight);
            var parts = weights
                .Select(w =>
                {
                    var exact = cents * w.Weight / total;
                    var floor = (long)Math.Floor(exact);
                    return (w.Id, Cents: floor, Frac: exact - floor);
                })
                .ToList();
            var left = cents - parts.Sum(p => p.Cents);
            var order = parts
                .Select((p, i) => (p, i))
                .OrderByDescending(x => x.p.Frac).ThenBy(x => x.p.Id)
                .Select(x => x.i)
                .ToList();
            for (var k = 0; k < left; k++)
            {
                var i = order[k % order.Count];
                parts[i] = (parts[i].Id, parts[i].Cents + 1, parts[i].Frac);
            }
            return parts.Select(p => (p.Id, p.Cents / 100m)).ToList();
        }

        public record SplitPlan(string Mode, List<Guid> With, List<SplitValueDto>? Values);

        /// <summary>
        /// The split asked for, checked: everyone in it allowed, amounts adding
        /// up to the total, percents to 100. Returns the plan or a message.
        /// </summary>
        private static (SplitPlan? Plan, string? Error) ReadSplit(string? mode, List<Guid>? splitWith,
            List<SplitValueDto>? values, decimal amount, Func<Guid, bool> allowed, List<Guid> everyone)
        {
            mode = string.IsNullOrWhiteSpace(mode) ? "equal" : mode.Trim().ToLowerInvariant();
            const string notOnTrip = "Everyone sharing an expense has to be on the trip.";

            if (mode == "equal")
            {
                var ids = splitWith is { Count: > 0 } ? splitWith.Distinct().ToList() : everyone;
                if (ids.Count == 0)
                    return (null, "Pick at least one person to split it with.");
                if (ids.Any(id => !allowed(id)))
                    return (null, notOnTrip);
                return (new SplitPlan("equal", ids, null), null);
            }
            if (mode is not ("amount" or "percent"))
                return (null, "Split has to be equal, amount or percent.");

            if (values == null || values.Any(v => v.Value < 0))
                return (null, "Shares can't be negative.");
            var given = values
                .GroupBy(v => v.UserId)
                .Select(g => new SplitValueDto { UserId = g.Key, Value = Math.Round(g.Sum(v => v.Value), 2) })
                .Where(v => v.Value > 0)
                .ToList();
            if (given.Count == 0)
                return (null, "Give at least one person a share.");
            if (given.Any(v => !allowed(v.UserId)))
                return (null, notOnTrip);

            var sum = given.Sum(v => v.Value);
            if (mode == "amount" && Math.Abs(sum - amount) > 0.01m)
                return (null, $"The amounts add up to {sum:0.##}, not {amount:0.##}.");
            if (mode == "percent" && Math.Abs(sum - 100m) > 0.01m)
                return (null, $"The percentages add up to {sum:0.##}%, not 100%.");

            return (new SplitPlan(mode, given.Select(v => v.UserId).ToList(), given), null);
        }

        private static void ApplySplit(TripExpense expense, SplitPlan plan)
        {
            expense.SplitWith = JoinIds(plan.With);
            expense.SplitMode = plan.Mode == "equal" ? null : plan.Mode;
            expense.SplitValues = plan.Values == null
                ? null
                : JsonSerializer.Serialize(plan.Values.Select(v => new { userId = v.UserId, value = v.Value }));
        }

        private static readonly JsonSerializerOptions ValuesJson = new(JsonSerializerDefaults.Web);
        private static List<SplitValueDto> ParseValues(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<SplitValueDto>();
            try { return JsonSerializer.Deserialize<List<SplitValueDto>>(json, ValuesJson) ?? new List<SplitValueDto>(); }
            catch (JsonException) { return new List<SplitValueDto>(); }
        }

        /// <summary>
        /// The fewest payments that settle everyone: the person who owes the
        /// most pays the person owed the most, until nobody's left.
        /// </summary>
        public static List<BalanceTransfer> SimplifyDebts(Dictionary<Guid, decimal> net)
        {
            var owed = net.Where(kv => kv.Value >= 0.01m).Select(kv => (kv.Key, kv.Value)).ToList();
            var owing = net.Where(kv => kv.Value <= -0.01m).Select(kv => (kv.Key, -kv.Value)).ToList();
            var transfers = new List<BalanceTransfer>();

            while (owed.Count > 0 && owing.Count > 0)
            {
                owed = owed.OrderByDescending(x => x.Item2).ThenBy(x => x.Key).ToList();
                owing = owing.OrderByDescending(x => x.Item2).ThenBy(x => x.Key).ToList();
                var (to, credit) = owed[0];
                var (from, debt) = owing[0];
                var amount = Math.Min(credit, debt);
                transfers.Add(new BalanceTransfer(from, to, amount));

                owed[0] = (to, credit - amount);
                owing[0] = (from, debt - amount);
                owed.RemoveAll(x => x.Item2 < 0.01m);
                owing.RemoveAll(x => x.Item2 < 0.01m);
            }
            return transfers;
        }

        // ── Helpers ─────────────────────────────────────────────────────────

        /// <summary>
        /// Who can edit or delete an expense: the trip's owner, whoever paid it,
        /// and whoever added it. Viewers never.
        /// </summary>
        private static bool CanChange(TripExpense expense, string role, Guid userId) =>
            role == "owner"
            || (role == "member" && (expense.PaidByMemberId == userId.ToString() || expense.CreatedByUserId == userId));

        /// <summary>
        /// "Rahul edited Dinner at Thalassa (₹2,400)", to whoever paid, when
        /// someone else did it. Straight away, not grouped. Never fails the request.
        /// </summary>
        private async Task TellPayers(Guid tripId, Guid actorId, IEnumerable<string?> payerIds, string change,
            TripExpense expense, Guid? targetId)
        {
            try
            {
                var recipients = payerIds
                    .Select(id => Guid.TryParse(id, out var g) ? g : Guid.Empty)
                    .Where(id => id != Guid.Empty && id != actorId)
                    .Distinct()
                    .ToList();
                if (recipients.Count == 0) return;

                // Only people still on the trip.
                var members = await CurrentMemberIds(tripId);
                recipients = recipients.Where(members.Contains).ToList();
                if (recipients.Count == 0) return;

                var trip = await _dbContext.Trips.Where(t => t.Id == tripId)
                    .Select(t => new { t.Name, t.Currency }).FirstOrDefaultAsync();
                var actorName = await _dbContext.Users.Where(u => u.Id == actorId)
                    .Select(u => u.Name).FirstOrDefaultAsync();
                var first = (actorName ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                var who = string.IsNullOrEmpty(first) ? "Someone" : first;
                var amount = TripNotifier.FormatAmount(expense.Amount, trip?.Currency);
                var body = $"{who} {change} your expense: {expense.Title} ({amount})";

                await _sender.SendAsync(recipients, tripId, actorId, NotificationKinds.Expenses,
                    trip?.Name ?? "Your trip", body, targetId: targetId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Push: couldn't tell the payer about expense {ExpenseId}", expense.Id);
            }
        }

        private object ToDto(TripExpense e, HashSet<Guid> memberIds, Dictionary<string, string> names) => new
        {
            e.Id,
            e.Title,
            e.Amount,
            Category = e.Category.ToString().ToLower(),
            e.Date,
            e.PaidByMemberId,
            // The payer's current name (they may have renamed themselves since).
            PaidByName = names.TryGetValue(e.PaidByMemberId ?? "", out var name) ? name : e.PaidByName,
            e.Notes,
            e.CreatedByUserId,
            SplitWith = ParseIds(e.SplitWith) ?? memberIds.ToList(),
            SplitMode = e.SplitMode ?? "equal",
            // As entered (amounts or percents), for editing; null when equal.
            SplitValues = e.SplitMode == null ? null : ParseValues(e.SplitValues).Select(v => new { v.UserId, v.Value }),
            // What each person's part comes to, in money.
            Shares = Guid.TryParse(e.PaidByMemberId, out var payer)
                ? SharesOf(e.Amount, e.SplitWith, e.SplitMode, e.SplitValues, payer, memberIds)
                    .Select(x => new { UserId = x.Id, Amount = x.Part })
                : null,
            e.CreatedAt,
            e.UpdatedAt
        };

        private static List<Guid>? ParseIds(string? csv)
        {
            if (string.IsNullOrWhiteSpace(csv)) return null;
            return csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => Guid.TryParse(s.Trim(), out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .Distinct()
                .ToList();
        }

        private static string JoinIds(IEnumerable<Guid> ids) => string.Join(",", ids);

        /// <summary>
        /// What someone is owed (positive) or owes (negative) on a trip, after
        /// repayments. Used before they leave: leaving isn't allowed until it's zero.
        /// </summary>
        public static async Task<decimal> NetFor(AppDbContext dbContext, Guid tripId, Guid userId)
        {
            var balances = await new TripExpensesController(dbContext).BuildBalances(tripId);
            return balances.People.FirstOrDefault(p => p.UserId == userId)?.Net ?? 0m;
        }

        /// <summary>
        /// Before someone leaves or is removed: expenses split "with everyone"
        /// (no list saved) are pinned to the people on the trip right now.
        /// Otherwise "everyone" would shrink once they're gone and their part of
        /// past costs would move onto the others. Doesn't save; the caller does.
        /// </summary>
        public static async Task PinEveryoneSplits(AppDbContext dbContext, Guid tripId)
        {
            var everyone = await dbContext.TripMembers
                .Where(m => m.TripId == tripId)
                .Select(m => m.UserId)
                .ToListAsync();
            var open = await dbContext.TripExpenses
                .Where(e => e.TripId == tripId && (e.SplitWith == null || e.SplitWith == ""))
                .ToListAsync();
            foreach (var expense in open)
                expense.SplitWith = JoinIds(everyone);
        }

        private async Task<HashSet<Guid>> CurrentMemberIds(Guid tripId) =>
            (await _dbContext.TripMembers
                .Where(m => m.TripId == tripId)
                .Select(m => m.UserId)
                .ToListAsync()).ToHashSet();

        private async Task<Dictionary<string, string>> NamesFor(IEnumerable<string?> userIds)
        {
            var ids = userIds
                .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .Distinct()
                .ToList();
            if (ids.Count == 0) return new Dictionary<string, string>();
            return await _dbContext.Users
                .Where(u => ids.Contains(u.Id) && u.Name != null)
                .ToDictionaryAsync(u => u.Id.ToString(), u => u.Name);
        }

        private async Task<Guid?> GetCurrentUserId()
        {
            var firebaseUid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(firebaseUid))
                return null;

            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.FirebaseId == firebaseUid);
            return user?.Id;
        }

        private async Task<string?> GetMemberRole(Guid tripId, Guid userId)
        {
            var member = await _dbContext.TripMembers
                .FirstOrDefaultAsync(m => m.TripId == tripId && m.UserId == userId);
            return member?.Role;
        }
    }
}
