using System.Text.Json;
using Amazon.SecretsManager;
using EvangelionERPV2.BillsModule.Application.Configs;
using EvangelionERPV2.BillsModule.Application.Services;
using EvangelionERPV2.EmailModule.Application.Interface;
using EvangelionERPV2.EmployeeModule.Application.Configs;
using EvangelionERPV2.EmployeeModule.Application.Services;
using EvangelionERPV2.OrderModule.Application.Interface;
using EvangelionERPV2.OrderModule.Application.Services;
using EvangelionERPV2.OrderModule.Domain.Repositories;
using EvangelionERPV2.ProductModule.Application.Interface;
using EvangelionERPV2.ProductModule.Application.Services;
using EvangelionERPV2.Shared.Auditing;
using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.DTOs;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Exceptions;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;

namespace EvangelionERPV2.Test.Resilience
{
    /// <summary>
    /// Every unit that writes money, stock or days, run while its commits fail: once rolled back and
    /// replayed, once committed with the acknowledgement lost. Either way it lands exactly once.
    /// </summary>
    public sealed class CommitFaultLedgerTests : IDisposable
    {
        private static readonly DateTime Today = DateTime.UtcNow.Date;

        private readonly LedgerTestDatabase _database = new();
        private readonly AppDbContext _context;
        private readonly Guid _enterpriseId = Guid.NewGuid();
        private readonly Guid _productId = Guid.NewGuid();
        private readonly Guid _employeeId = Guid.NewGuid();
        private readonly Guid _accrualId = Guid.NewGuid();

        public CommitFaultLedgerTests() => _context = _database.CreateContext();

        public void Dispose() => _database.Dispose();

        public static TheoryData<CommitFault> Faults => new(CommitFault.RolledBack, CommitFault.AcknowledgementLost);

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task ASupplierBillWithReceipt_BooksTheBillTheStockAndTheBalanceOnce(CommitFault fault)
        {
            await SeedAsync();

            await UnderAsync(fault, () => PayableBills().CreateWithReceiptAsync(NewBill()));

            Assert.Equal(20m, Assert.Single(await _context.PayableBill.AsNoTracking().ToListAsync()).Amount);
            Assert.Single(await _context.PayableBillProduct.AsNoTracking().ToListAsync());
            await AssertStockAsync(12m, movements: 1);
            await AssertBalanceAsync(-20m);
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task AnExistingBill_IsPaidReceivedAndRefundedOnce(CommitFault fault)
        {
            await SeedAsync();
            var bill = NewBill();
            bill.IsPaid = false;
            bill = await PayableBills().CreateAsync(bill);

            await UnderAsync(fault, () => PayableBills().MarkProductsReceivedAsync(bill.Id, _enterpriseId));
            await AssertStockAsync(12m, movements: 1);

            var paid = await PayableBills().GetByIdAsync(bill.Id, _enterpriseId);
            paid!.IsPaid = true;
            paid.Items = null;
            await UnderAsync(fault, () => PayableBills().UpdateAsync(paid, _enterpriseId));
            await AssertBalanceAsync(-20m);

            await UnderAsync(fault, () => PayableBills().RefundAsync(bill.Id, _enterpriseId, "Devolvido"));
            await AssertStockAsync(10m, movements: 2);
            await AssertBalanceAsync(0m);
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task APayrollRun_BillsEachEmployeeOnce(CommitFault fault)
        {
            await SeedAsync();
            var month = Today.AddMonths(-1);

            var run = await UnderAsync(fault, () => Payroll().GeneratePayrollAsync(_enterpriseId, month.Year, month.Month));

            Assert.Single(run);
            Assert.Single(await _context.PayableBill.AsNoTracking().ToListAsync());
            Assert.Single(await _context.PayrollBillDetail.AsNoTracking().ToListAsync());
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task AVacation_IsBookedAndPaidOnce(CommitFault fault)
        {
            await SeedAsync();
            var start = Today.AddDays(40);

            var accrual = await UnderAsync(fault, () => Vacations().ScheduleAsync(_accrualId, _enterpriseId, start, 14));

            Assert.Equal(14, accrual.ScheduledDays);
            Assert.Equal(14, (await _context.EmployeeVacationAccrual.AsNoTracking().SingleAsync()).ScheduledDays);
            Assert.Single(await _context.EmployeeAbsence.AsNoTracking().ToListAsync());

            Assert.Single(await UnderAsync(fault, () => VacationPay().GenerateAsync(_enterpriseId, _accrualId)));
            Assert.Single(await _context.PayableBill.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task ABookingThatLosesTheRace_IsCheckedAgainstTheWinner()
        {
            await SeedAsync();
            _database.Commits.BeforeNextTransaction = () =>
                Vacations(_database.CreateContext()).ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(40), 14);

            var error = await Assert.ThrowsAsync<InsertDatabaseException>(
                () => Vacations().ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(45), 14));

            Assert.Contains("overlaps", error.Message);
            await AssertBookedAsync(14);
        }

        [Fact]
        public async Task BookingsAtTheSameMoment_LetOnlyOneThrough()
        {
            await SeedAsync();
            var bookings = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                try
                {
                    await Vacations(_database.CreateContext()).ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(40), 14);
                    return true;
                }
                catch (InsertDatabaseException refused) when (refused.InnerException == null)
                {
                    return false;
                }
            })).ToList();

            Assert.Single(await Task.WhenAll(bookings), booked => booked);
            await AssertBookedAsync(14);
        }

        [Fact]
        public async Task ALedgerRefresh_KeepsABookingMadeWhileItRan()
        {
            await SeedAsync();
            _database.Commits.BeforeNextTransaction = () =>
                Vacations(_database.CreateContext()).ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(40), 14);

            await Vacations().RefreshAsync(_employeeId, _enterpriseId);

            await AssertBookedAsync(14);
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task SoldDays_AreTakenOnce(CommitFault fault)
        {
            await SeedAsync();

            var accrual = await UnderAsync(fault, () => Vacations().SellDaysAsync(
                _accrualId, _enterpriseId, 5, requestedOn: Today.AddMonths(-12)));

            Assert.Equal(5, accrual.SoldDays);
            Assert.Equal(5, (await _context.EmployeeVacationAccrual.AsNoTracking().SingleAsync(row => row.Id == _accrualId)).SoldDays);
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task ADirectVacationAbsence_IsWrittenChangedAndRemovedOnce(CommitFault fault)
        {
            await SeedAsync();

            var absence = await UnderAsync(fault, () => Absences().CreateAsync(NewVacation(40, 14)));
            Assert.Equal(absence.Id, Assert.Single(await _context.EmployeeAbsence.AsNoTracking().ToListAsync()).Id);
            await AssertBookedAsync(14);

            absence.EndDate = absence.StartDate.AddDays(4);
            await UnderAsync(fault, () => Absences().UpdateAsync(absence));
            Assert.Equal(absence.EndDate, (await _context.EmployeeAbsence.AsNoTracking().SingleAsync()).EndDate);
            await AssertBookedAsync(5);

            await UnderAsync(fault, () => Absences().DeleteAsync(absence.Id));
            Assert.False((await _context.EmployeeAbsence.AsNoTracking().SingleAsync()).IsActive);
            await AssertBookedAsync(0);
        }

        [Fact]
        public async Task ADirectVacationAbsence_CountsAgainstTheNextBookingAtOnce()
        {
            await SeedAsync();
            await Absences().CreateAsync(NewVacation(40, 14));

            var error = await Assert.ThrowsAsync<InsertDatabaseException>(
                () => Vacations().ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(60), 20));

            Assert.Contains("Only 16 day(s) remain", error.Message);
        }

        [Fact]
        public async Task AVacationAbsenceTurnedIntoAFalta_GivesItsDaysBack()
        {
            await SeedAsync();
            var absence = await Absences().CreateAsync(NewVacation(40, 14));
            absence.Type = (int)EnumEmployeeAbsenceType.Falta;

            await Absences().UpdateAsync(absence);

            await AssertBookedAsync(0);
        }

        public enum BillChange { Edit, Delete, Refund }

        [Theory]
        [InlineData(BillChange.Edit)]
        [InlineData(BillChange.Delete)]
        [InlineData(BillChange.Refund)]
        public async Task AChangeToAVacationBill_WaitsForTheAccrualLock(BillChange change)
        {
            await SeedAsync();
            var bill = NewVacationBill(20m, dueIn: 0);
            await _database.SeedAsync(bill, new PayableBillProduct
            {
                Id = Guid.NewGuid(), PayableBillId = bill.Id, ProductId = _productId, Quantity = 2m, UnitValue = 10m, LineAmount = 20m, IsActive = true
            });
            var rival = new Repository<EmployeeVacationAccrual>(_database.CreateContext());
            Task<PayableBill>? changed = null;

            await rival.ExecuteInTransactionAsync(async () =>
            {
                await rival.LockForUpdateAsync(_accrualId);
                changed = Task.Run(() => ChangeAsync(PayableBills(_database.CreateContext()), bill.Id, change));
                Assert.NotSame(changed, await Task.WhenAny(changed, Task.Delay(1500)));
            });

            await changed!;
            var stored = await _context.PayableBill.AsNoTracking().SingleAsync();
            Assert.Equal(change == BillChange.Edit, stored.Description == "Editada");
            Assert.Equal(change != BillChange.Delete, stored.IsActive);
            Assert.Equal(change == BillChange.Refund, stored.RefundedAt.HasValue);
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task APaidVacationBillWithoutItems_IsRefundedOnceAndCanBeBilledAgain(CommitFault fault)
        {
            await SeedAsync();
            await Vacations().ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(40), 14);
            var billId = Assert.Single(await VacationPay().GenerateAsync(_enterpriseId, _accrualId)).PayableBillId;
            var paid = await PayableBills().GetByIdAsync(billId, _enterpriseId);
            paid!.IsPaid = true;
            paid.Items = null;
            await PayableBills().UpdateAsync(paid, _enterpriseId);
            await AssertBalanceAsync(-paid.Amount);

            var refunded = await UnderAsync(fault, () => PayableBills().RefundAsync(billId, _enterpriseId, "Férias canceladas"));

            Assert.NotNull(refunded.RefundedAt);
            await AssertBalanceAsync(0m);
            Assert.NotEqual(billId, Assert.Single(await VacationPay().GenerateAsync(_enterpriseId, _accrualId)).PayableBillId);
        }

        [Theory]
        [InlineData(CommitFault.RolledBack, BillChange.Refund)]
        [InlineData(CommitFault.AcknowledgementLost, BillChange.Refund)]
        [InlineData(CommitFault.RolledBack, BillChange.Delete)]
        [InlineData(CommitFault.AcknowledgementLost, BillChange.Delete)]
        public async Task ARemovedVacationBill_HandsItsProvisionToTheOneStillStanding(CommitFault fault, BillChange change)
        {
            await SeedAsync();
            var month = Today.AddMonths(-12);
            var first = NewVacationBill(100m, dueIn: 0, isPaid: true);
            var second = NewVacationBill(80m, dueIn: 30, isPaid: true);
            await _database.SeedAsync(first, second, new PayrollBillDetail
            {
                Id = Guid.NewGuid(), EmployeeId = _employeeId, EnterpriseId = _enterpriseId, PayableBillId = first.Id,
                ReferenceYear = month.Year, ReferenceMonth = month.Month, VacationProvision = 120m, IsActive = true
            });
            await _context.Enterprise.ExecuteUpdateAsync(set => set.SetProperty(row => row.CurrentBalance, -180m));

            await Drawdown(_context).RecalculateAsync(_accrualId);
            await AssertProvisionAsync(consumed: 120m, secondAmount: 60m, balance: -60m);

            await UnderAsync(fault, () => ChangeAsync(PayableBills(), first.Id, change));
            await AssertProvisionAsync(consumed: 80m, secondAmount: 0m, balance: 0m);

            await UnderAsync(fault, () => ChangeAsync(PayableBills(), second.Id, change));
            Assert.Equal(0m, (await _context.PayrollBillDetail.AsNoTracking().SingleAsync()).VacationProvisionConsumed);
            await AssertBalanceAsync(0m);

            async Task AssertProvisionAsync(decimal consumed, decimal secondAmount, decimal balance)
            {
                Assert.Equal(consumed, (await _context.PayrollBillDetail.AsNoTracking().SingleAsync()).VacationProvisionConsumed);
                Assert.Equal(secondAmount, (await _context.PayableBill.AsNoTracking().SingleAsync(row => row.Id == second.Id)).Amount);
                await AssertBalanceAsync(balance);
            }
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task AHandEditedVacationBill_LeavesTheOverwrittenAmountAndTheReasonInTheAuditTrail(CommitFault fault)
        {
            await SeedAsync();
            var month = Today.AddMonths(-12);
            var first = NewVacationBill(100m, dueIn: 0);
            var second = NewVacationBill(80m, dueIn: 30);
            await _database.SeedAsync(first, second, new PayrollBillDetail
            {
                Id = Guid.NewGuid(), EmployeeId = _employeeId, EnterpriseId = _enterpriseId, PayableBillId = first.Id,
                ReferenceYear = month.Year, ReferenceMonth = month.Month, VacationProvision = 120m, IsActive = true
            });
            await Drawdown(_context).RecalculateAsync(_accrualId);
            await PayableBills().UpdateAsync(new PayableBill
            {
                Id = second.Id, Description = "Editada", DueDate = second.DueDate, Amount = 75m, BillType = (int)EnumPayableBillType.Vacation
            }, _enterpriseId);
            await _context.AuditTrails.ExecuteDeleteAsync();

            await UnderAsync(fault, () => PayableBills().DeleteAsync(first.Id, _enterpriseId));

            var entry = Assert.Single(await _context.AuditTrails.AsNoTracking().ToListAsync());
            Assert.Equal((nameof(PayableBill), second.Id, (Guid?)_enterpriseId, "EDIT"),
                (entry.EntityName, entry.EntityId, entry.EnterpriseId, entry.Action));
            using var changes = JsonDocument.Parse(entry.ChangesJson);
            var amount = changes.RootElement.GetProperty("Amount");
            Assert.Equal((75m, 0m), (amount.GetProperty("OldValue").GetDecimal(), amount.GetProperty("NewValue").GetDecimal()));
            Assert.Equal("Vacation provision recalculated: gross 80.00 less 80.00 already provisioned.",
                changes.RootElement.GetProperty("Reason").GetProperty("NewValue").GetString());
        }

        private async Task<PayableBill> ChangeAsync(PayableBillService bills, Guid billId, BillChange change)
        {
            if (change == BillChange.Delete)
                return await bills.DeleteAsync(billId, _enterpriseId);
            if (change == BillChange.Refund)
                return await bills.RefundAsync(billId, _enterpriseId, "Devolvido");

            return await bills.UpdateAsync(new PayableBill
            {
                Id = billId, Description = "Editada", DueDate = Today, Amount = 20m, BillType = (int)EnumPayableBillType.Vacation
            }, _enterpriseId);
        }

        private PayableBill NewVacationBill(decimal gross, int dueIn, bool isPaid = false) => new()
        {
            Id = Guid.NewGuid(), EnterpriseId = _enterpriseId, Description = "Férias", Amount = gross, GrossAmount = gross,
            DueDate = Today.AddDays(dueIn), IsPaid = isPaid, PaidAt = isPaid ? Today : null, IsActive = true,
            BillType = (int)EnumPayableBillType.Vacation, EmployeeVacationAccrualId = _accrualId
        };

        [Fact]
        public async Task ADirectVacationAbsenceThatLosesTheRace_IsCheckedAgainstTheBooking()
        {
            await SeedAsync();
            _database.Commits.BeforeNextTransaction = () =>
                Vacations(_database.CreateContext()).ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(40), 14);

            var error = await Assert.ThrowsAsync<InsertDatabaseException>(() => Absences().CreateAsync(NewVacation(45, 14)));

            Assert.Contains("overlaps", error.Message);
            await AssertBookedAsync(14);
        }

        [Fact]
        public async Task DirectAbsencesOfAnEmployeeWithoutAccruals_LetOnlyOneThrough()
        {
            await SeedAsync();
            await _context.EmployeeVacationAccrual.ExecuteDeleteAsync();

            var attempts = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                try
                {
                    await Absences(_database.CreateContext()).CreateAsync(NewVacation(40, 14));
                    return true;
                }
                catch (InsertDatabaseException refused) when (refused.InnerException == null)
                {
                    return false;
                }
            })).ToList();

            Assert.Single(await Task.WhenAll(attempts), booked => booked);
            Assert.Single(await _context.EmployeeAbsence.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task ADirectVacationAbsence_WaitsForTheEmployeeLock()
        {
            await SeedAsync();
            await _context.EmployeeVacationAccrual.ExecuteDeleteAsync();
            var rival = new Repository<Employee>(_database.CreateContext());
            Task<EmployeeAbsence>? booking = null;

            await rival.ExecuteInTransactionAsync(async () =>
            {
                await rival.LockForUpdateAsync(_employeeId);
                booking = Task.Run(() => Absences(_database.CreateContext()).CreateAsync(NewVacation(40, 14)));
                Assert.NotSame(booking, await Task.WhenAny(booking, Task.Delay(1500)));
            });

            await booking!;
            Assert.Single(await _context.EmployeeAbsence.AsNoTracking().ToListAsync());
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task AFalta_ReachesTheAccrualWhenItIsSavedChangedOrRemoved(CommitFault fault)
        {
            await SeedAsync();
            var falta = NewVacation(-300, 6);
            falta.Type = (int)EnumEmployeeAbsenceType.Falta;

            falta = await UnderAsync(fault, () => Absences().CreateAsync(falta));
            await AssertEntitledAsync(24);

            falta.IsJustified = true;
            await UnderAsync(fault, () => Absences().UpdateAsync(falta));
            await AssertEntitledAsync(30);

            falta.IsJustified = false;
            await Absences().UpdateAsync(falta);
            await AssertEntitledAsync(24);

            await UnderAsync(fault, () => Absences().DeleteAsync(falta.Id));
            await AssertEntitledAsync(30);

            async Task AssertEntitledAsync(int days) =>
                Assert.Equal(days, (await _context.EmployeeVacationAccrual.AsNoTracking().SingleAsync()).EntitledDays);
        }

        [Fact]
        public async Task ADirectVacationAbsence_CannotTakeMoreDaysThanRemain()
        {
            await SeedAsync();
            await Vacations().SellDaysAsync(_accrualId, _enterpriseId, 5, requestedOn: Today.AddMonths(-12));
            var absence = await Absences().CreateAsync(NewVacation(40, 14));

            var refused = await Assert.ThrowsAsync<InsertDatabaseException>(() => Absences().CreateAsync(NewVacation(60, 12)));
            Assert.Contains("Only 11 day(s) remain", refused.Message);

            absence.EndDate = absence.StartDate.AddDays(25);
            refused = await Assert.ThrowsAsync<InsertDatabaseException>(() => Absences().UpdateAsync(absence));
            Assert.Contains("Only 25 day(s) remain", refused.Message);
            await AssertBookedAsync(14);

            absence.EndDate = absence.StartDate.AddDays(24);
            await Absences().UpdateAsync(absence);
            await AssertBookedAsync(25);
        }

        [Fact]
        public async Task AVacationAlreadyOverItsAccrual_CanStillBeShortened()
        {
            await SeedAsync();
            var absence = NewVacation(40, 40);
            absence.Id = Guid.NewGuid();
            await _database.SeedAsync(absence);

            absence.EndDate = absence.StartDate.AddDays(34);
            await Absences().UpdateAsync(absence);
            Assert.Equal(absence.EndDate, (await _context.EmployeeAbsence.AsNoTracking().SingleAsync()).EndDate);

            absence.EndDate = absence.StartDate.AddDays(35);
            await Assert.ThrowsAsync<InsertDatabaseException>(() => Absences().UpdateAsync(absence));
        }

        [Theory]
        [InlineData(-300)]
        [InlineData(600)]
        public async Task ADirectVacationAbsenceNoAccrualCanPayFor_IsRefused(int startsIn)
        {
            await SeedAsync();

            var refused = await Assert.ThrowsAsync<InsertDatabaseException>(() => Absences().CreateAsync(NewVacation(startsIn, 5)));

            Assert.Null(refused.InnerException);
            Assert.Contains("outside every open período concessivo", refused.Message);
            Assert.Empty(await _context.EmployeeAbsence.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task ADirectVacationAbsenceOnALapsedAccrual_IsRefused()
        {
            await SeedAsync();
            await _context.EmployeeVacationAccrual.ExecuteUpdateAsync(
                set => set.SetProperty(row => row.Status, (int)EnumVacationAccrualStatus.Lapsed));

            var refused = await Assert.ThrowsAsync<InsertDatabaseException>(() => Absences().CreateAsync(NewVacation(40, 14)));

            Assert.Contains("outside every open período concessivo", refused.Message);
        }

        [Fact]
        public async Task ADirectVacationAbsence_IsCheckedAgainstAnAccrualTheLedgerHasNotCreatedYet()
        {
            await SeedAsync();

            var refused = await Assert.ThrowsAsync<InsertDatabaseException>(() => Absences().CreateAsync(NewVacation(250, 31)));
            Assert.Contains("Only 30 day(s) remain", refused.Message);

            await Absences().CreateAsync(NewVacation(250, 30));
            await Vacations().RefreshAsync(_employeeId, _enterpriseId);

            var next = await _context.EmployeeVacationAccrual.AsNoTracking().SingleAsync(row => row.Id != _accrualId);
            Assert.Equal(30, next.ScheduledDays);
        }

        [Fact]
        public async Task AStoredVacationNoAccrualPaysFor_CanOnlyKeepOrGiveBackItsDays()
        {
            await SeedAsync();
            var absence = NewVacation(-300, 10);
            absence.Id = Guid.NewGuid();
            await _database.SeedAsync(absence);

            absence.EndDate = absence.StartDate.AddDays(4);
            await Absences().UpdateAsync(absence);
            Assert.Equal(absence.EndDate, (await _context.EmployeeAbsence.AsNoTracking().SingleAsync()).EndDate);

            absence.EndDate = absence.StartDate.AddDays(5);
            await Assert.ThrowsAsync<InsertDatabaseException>(() => Absences().UpdateAsync(absence));
        }

        [Fact]
        public async Task AFaltaDuringAVacation_IsStillRecorded()
        {
            await SeedAsync();
            await Absences().CreateAsync(NewVacation(40, 14));
            var falta = NewVacation(45, 1);
            falta.Type = (int)EnumEmployeeAbsenceType.Falta;

            await Absences().CreateAsync(falta);

            Assert.Equal(2, await _context.EmployeeAbsence.CountAsync());
        }

        [Fact]
        public async Task BookingsAndDirectAbsencesAtTheSameMoment_LetOnlyOneThrough()
        {
            await SeedAsync();
            var attempts = Enumerable.Range(0, 6).Select(index => Task.Run(async () =>
            {
                try
                {
                    var context = _database.CreateContext();
                    if (index % 2 == 0)
                        await Vacations(context).ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(40), 14);
                    else
                        await Absences(context).CreateAsync(NewVacation(40, 14));
                    return true;
                }
                catch (InsertDatabaseException refused) when (refused.InnerException == null)
                {
                    return false;
                }
            })).ToList();

            Assert.Single(await Task.WhenAll(attempts), booked => booked);
            Assert.Single(await _context.EmployeeAbsence.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task VacationPayAtTheSameMoment_BillsTheStretchOnce()
        {
            await SeedAsync();
            await Vacations().ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(40), 14);

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(
                () => VacationPay(_database.CreateContext()).GenerateAsync(_enterpriseId, _accrualId))));

            Assert.Single(await _context.PayableBill.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task VacationPay_IncludesDaysSoldWhileItRan()
        {
            await SeedAsync();
            await Vacations().ScheduleAsync(_accrualId, _enterpriseId, Today.AddDays(40), 14);
            _database.Commits.BeforeNextTransaction = () => Vacations(_database.CreateContext()).SellDaysAsync(
                _accrualId, _enterpriseId, 5, requestedOn: Today.AddMonths(-12));

            await VacationPay().GenerateAsync(_enterpriseId, _accrualId);

            Assert.Equal(5, (await _context.PayableBill.AsNoTracking().SingleAsync()).AbonoDaysSettled);
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task ALapsedAccrual_IsMarkedOnce(CommitFault fault)
        {
            await SeedAsync();
            await CloseConcessionAsync();

            Assert.Equal(1, await UnderAsync(fault, () => Lapses().SweepLapsedAsync()));
            Assert.Equal((int)EnumVacationAccrualStatus.Lapsed, (await _context.EmployeeVacationAccrual.AsNoTracking().SingleAsync()).Status);
        }

        [Fact]
        public async Task TheLapseSweep_KeepsAChangeMadeWhileItRan()
        {
            await SeedAsync();
            await CloseConcessionAsync();
            _database.Commits.BeforeNextTransaction = () => _database.CreateContext().EmployeeVacationAccrual
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.TakenDays, 30));

            Assert.Equal(0, await Lapses().SweepLapsedAsync());

            var accrual = await _context.EmployeeVacationAccrual.AsNoTracking().SingleAsync();
            Assert.Equal((30, (int)EnumVacationAccrualStatus.Available), (accrual.TakenDays, accrual.Status));
        }

        private Task CloseConcessionAsync() => _context.EmployeeVacationAccrual
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ConcessionDeadline, Today.AddDays(-1)));

        private EmployeeAbsence NewVacation(int startsIn, int days) => new()
        {
            EmployeeId = _employeeId, EnterpriseId = _enterpriseId, Type = (int)EnumEmployeeAbsenceType.Vacation,
            StartDate = Today.AddDays(startsIn), EndDate = Today.AddDays(startsIn + days - 1), IsActive = true
        };

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task ADunningReminder_IsLoggedAndSentOnce(CommitFault fault)
        {
            await SeedAsync();
            var customerId = Guid.NewGuid();
            await _database.SeedAsync(
                new Customer { Id = customerId, Name = "Ana", Email = "ana@example.com", EnterpriseId = _enterpriseId, IsActive = true },
                new Order
                {
                    Id = Guid.NewGuid(), EnterpriseId = _enterpriseId, CustomerId = customerId, TotalValue = 20m,
                    PaymentScheduledDate = Today, Status = (int)EnumOrderStatus.Pending, IsActive = true
                });
            await _context.Enterprise.ExecuteUpdateAsync(set => set.SetProperty(row => row.ShouldSendDunning, true));
            var email = new Mock<IEmailService<EmailStructure>>();
            var dunning = new DunningService(Repository<Enterprise>(), Repository<Order>(), Repository<Bill>(), Repository<Customer>(),
                Repository<DunningLog>(), () => email.Object, Options.Create(new DunningSettings { Enabled = true, OffsetDays = [0] }));

            Assert.Equal(1, await UnderAsync(fault, () => dunning.SweepAsync()));

            Assert.Single(await _context.DunningLog.AsNoTracking().ToListAsync());
            Assert.Single(email.Invocations);
        }

        private async Task AssertBookedAsync(int days)
        {
            Assert.Equal(days, (await _context.EmployeeVacationAccrual.AsNoTracking().SingleAsync(row => row.Id == _accrualId)).ScheduledDays);
            Assert.Single(await _context.EmployeeAbsence.AsNoTracking().ToListAsync());
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task AnOrder_IsCreatedShippedAndRefundedOnce(CommitFault fault)
        {
            await SeedAsync();
            var orders = Orders();

            var order = await UnderAsync(fault, () => orders.CreateAsync(NewOrder()));
            Assert.Equal(order.Id, Assert.Single(await _context.Order.AsNoTracking().ToListAsync()).Id);
            Assert.Single(await _context.OrderedProduct.AsNoTracking().ToListAsync());
            await AssertStockAsync(8m, movements: 1);

            await UnderAsync(fault, () => Task.FromResult(orders.Update(
                new Order { Id = order.Id, Status = (int)EnumOrderStatus.Paid }, _enterpriseId)));
            await AssertBalanceAsync(20m);

            await UnderAsync(fault, () => orders.RefundAsync(order.Id, _enterpriseId, "Devolvido"));
            await AssertStockAsync(10m, movements: 2);
            await AssertBalanceAsync(0m);
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task ADeletedOrder_LeavesTheBalanceOnce(CommitFault fault)
        {
            await SeedAsync();
            var order = NewOrder();
            order.Status = (int)EnumOrderStatus.Paid;
            await Orders().CreateAsync(order);
            await AssertBalanceAsync(20m);

            await UnderAsync(fault, () => Task.FromResult(Orders().Delete(order.Id, _enterpriseId)));

            await AssertBalanceAsync(0m);
        }

        [Theory]
        [MemberData(nameof(Faults))]
        public async Task AQuote_BecomesOneOrder(CommitFault fault)
        {
            await SeedAsync();
            var quoteId = Guid.NewGuid();
            await _database.SeedAsync(
                new Quote
                {
                    Id = quoteId, EnterpriseId = _enterpriseId, Number = 1, TotalValue = 20m,
                    Status = (int)EnumQuoteStatus.Sent, ValidUntil = Today.AddDays(10), IsActive = true
                },
                new QuoteItem { Id = Guid.NewGuid(), QuoteId = quoteId, ProductId = _productId, Quantity = 2m, UnitValue = 10m, IsActive = true });

            var quote = await UnderAsync(fault, () => Quotes().ConvertAsync(quoteId, _enterpriseId, new ConvertQuoteRequestDTO()));

            Assert.Equal((int)EnumQuoteStatus.Converted, quote.Status);
            Assert.Equal(quote.ConvertedOrderId, Assert.Single(await _context.Order.AsNoTracking().ToListAsync()).Id);
            await AssertStockAsync(8m, movements: 1);
        }

        [Fact]
        public async Task AUnitThatReturnsWithoutCommitting_LeavesNothingBehind()
        {
            await SeedAsync();
            var markers = await _context.ProcessedMessage.CountAsync();

            var result = await _context.InTransactionAsync<int>(async (_, token) =>
            {
                await _context.Database.ExecuteSqlAsync($"UPDATE Product SET StorageQuantity = 0", token);
                return 7;
            }, CancellationToken.None);

            Assert.Equal(7, result);
            await AssertStockAsync(10m, movements: 0);
            Assert.Equal(markers, await _context.ProcessedMessage.CountAsync());
        }

        private async Task<T> UnderAsync<T>(CommitFault fault, Func<Task<T>> unit)
        {
            var failed = _database.Commits.Failed;
            _database.Commits.Fault = fault;
            try
            {
                return await unit();
            }
            finally
            {
                _database.Commits.Fault = CommitFault.None;
                Assert.True(_database.Commits.Failed > failed);
            }
        }

        private async Task AssertStockAsync(decimal expected, int movements)
        {
            Assert.Equal(expected, (await _context.Product.AsNoTracking().SingleAsync()).StorageQuantity);
            Assert.Equal(movements, await _context.StockMovement.CountAsync());
        }

        private async Task AssertBalanceAsync(decimal expected) =>
            Assert.Equal(expected, (await _context.Enterprise.AsNoTracking().SingleAsync()).CurrentBalance);

        private Task SeedAsync() => _database.SeedAsync(
            new Enterprise { Id = _enterpriseId, Name = "Loja", IsActive = true },
            new Product
            {
                Id = _productId, Name = "Item", EnterpriseId = _enterpriseId, DefaultValue = 10m, StorageQuantity = 10m,
                UnitOfMeasure = nameof(EnumUnitOfMeasure.Unit), IsActive = true
            },
            new Employee
            {
                Id = _employeeId, Name = "Ana", EnterpriseId = _enterpriseId, Salary = 3000m,
                HireDate = Today.AddMonths(-18), IsActive = true
            },
            new EmployeeVacationAccrual
            {
                Id = _accrualId, EmployeeId = _employeeId, EnterpriseId = _enterpriseId, EntitledDays = 30,
                AcquisitionStart = Today.AddMonths(-18), AcquisitionEnd = Today.AddMonths(-6).AddDays(-1),
                ConcessionDeadline = Today.AddMonths(6).AddDays(-1), Status = (int)EnumVacationAccrualStatus.Available, IsActive = true
            });

        private PayableBill NewBill() => new()
        {
            EnterpriseId = _enterpriseId, Description = "Fornecedor", DueDate = Today, IsPaid = true,
            BillType = (int)EnumPayableBillType.ProductStock,
            Items = [new PayableBillProduct { ProductId = _productId, Quantity = 2m, UnitValue = 10m }]
        };

        private Order NewOrder() => new()
        {
            EnterpriseId = _enterpriseId, Status = (int)EnumOrderStatus.Pending, PaymentScheduledDate = Today.AddDays(5), IsActive = true,
            OrderedProduct = [new OrderedProduct { ProductId = _productId, Quantity = 2m, Value = 10m, IsActive = true }]
        };

        private Repository<T> Repository<T>() where T : BaseEntity => new(_context);

        private ProductService Products(AppDbContext? context = null) => new(new Repository<Product>(context ?? _context), new ConfigurationBuilder().Build(),
            new AWSKMSKeyProvider(new Mock<IAmazonSecretsManager>().Object, new ConfigurationBuilder().Build()),
            new Mock<IProductReportGeneratorService>().Object, context ?? _context);

        private PayableBillService PayableBills(AppDbContext? context = null)
        {
            context ??= _context;
            return new PayableBillService(new Repository<PayableBill>(context), new Repository<PayableBillProduct>(context),
                new Repository<Product>(context), new Repository<Enterprise>(context), new Repository<StockMovement>(context),
                Products(context), new Repository<EmployeeVacationAccrual>(context), Drawdown(context), context);
        }

        private static VacationProvisionDrawdownService Drawdown(AppDbContext context) => new(
            new Repository<EmployeeVacationAccrual>(context), new Repository<PayableBill>(context),
            new Repository<PayrollBillDetail>(context), new Repository<Enterprise>(context), new AuditTrailWriter(context));

        private PayrollService Payroll() => new(Repository<EnterprisePayrollSettings>(), Repository<Employee>(),
            Repository<EmployeeAbsence>(), Repository<PayableBill>(), Repository<PayrollBillDetail>(), PayableBills());

        private EmployeeVacationService Vacations(AppDbContext? context = null) => new(
            new Repository<EmployeeVacationAccrual>(context ?? _context), new Repository<EmployeeAbsence>(context ?? _context),
            new Repository<Employee>(context ?? _context), new Repository<PayableBill>(context ?? _context));

        private EmployeeAbsenceService Absences(AppDbContext? context = null) => new(
            new Repository<EmployeeAbsence>(context ?? _context), new Repository<EmployeeVacationAccrual>(context ?? _context),
            new Repository<Employee>(context ?? _context));

        private EmployeeVacationLapseService Lapses() => new(Repository<EmployeeVacationAccrual>(), Options.Create(new EmployeeVacationSettings()));

        private VacationPayService VacationPay(AppDbContext? context = null)
        {
            context ??= _context;
            return new VacationPayService(new Repository<EmployeeVacationAccrual>(context), new Repository<Employee>(context),
                new Repository<EmployeeAbsence>(context), new Repository<PayableBill>(context), PayableBills(context), Drawdown(context));
        }

        private OrderService Orders()
        {
            var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
            return new OrderService(Repository<Order>(), new OrderRepository(_context, cache), Repository<Product>(),
                Repository<OrderedProduct>(), Repository<Enterprise>(), Repository<Customer>(), Repository<Bill>(), Products(),
                new Mock<IOrderRabbitMQManager>().Object, new Mock<IOrderReportGeneratorService>().Object, appDbContext: _context);
        }

        private QuoteService Quotes() => new(new QuoteRepository(_context), Repository<QuoteItem>(), Repository<Product>(),
            Repository<Customer>(), Orders());
    }
}
