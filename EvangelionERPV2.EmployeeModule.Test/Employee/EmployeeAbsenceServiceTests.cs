using EvangelionERPV2.EmployeeModule.Application.Services;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Exceptions;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Utils;
using Moq;
using System.Linq.Expressions;
using System.Reflection;

namespace EvangelionERPV2.EmployeeModule.Test
{
    [Collection(EmployeeServiceTests.EncryptionKeyCollection)]
    public class EmployeeAbsenceServiceTests
    {
        private const string PlainCid = "M54.5";

        [Fact]
        public async Task CreateAsync_WithACid_ShouldStoreItEncrypted()
        {
            EnsureEncryptionKeyInitialized();
            var (sut, store) = BuildSut();

            var created = await sut.CreateAsync(BuildAbsence(EnumEmployeeAbsenceType.Atestado), PlainCid);

            var stored = Assert.Single(store);
            Assert.Same(created, stored);
            Assert.NotNull(stored.Cid);
            Assert.NotEqual(PlainCid, stored.Cid);
            Assert.Equal(PlainCid, SharedFunctions.Decrypt(stored.Cid!));
        }

        [Fact]
        public async Task CreateAsync_WithoutACid_ShouldStoreNull()
        {
            var (sut, store) = BuildSut();

            await sut.CreateAsync(BuildAbsence(EnumEmployeeAbsenceType.Falta));

            Assert.Null(Assert.Single(store).Cid);
        }

        [Fact]
        public async Task CreateAsync_WithACidOnSomethingOtherThanAnAtestado_ShouldThrow()
        {
            EnsureEncryptionKeyInitialized();
            var (sut, store) = BuildSut();

            await Assert.ThrowsAsync<InsertDatabaseException>(
                () => sut.CreateAsync(BuildAbsence(EnumEmployeeAbsenceType.Falta), PlainCid));

            Assert.Empty(store);
        }

        [Fact]
        public async Task CreateAsync_WhenEncryptionIsUnavailable_ShouldRefuseToStoreThePlainCid()
        {
            var encryptionField = EncryptionKeyField();
            var originalValue = encryptionField?.GetValue(null);
            try
            {
                encryptionField?.SetValue(null, string.Empty);
                var (sut, store) = BuildSut();

                await Assert.ThrowsAsync<InsertDatabaseException>(
                    () => sut.CreateAsync(BuildAbsence(EnumEmployeeAbsenceType.Atestado), PlainCid));

                Assert.Empty(store);
            }
            finally
            {
                encryptionField?.SetValue(null, originalValue);
            }
        }

        [Fact]
        public async Task CreateAsync_WithAnEndDateBeforeTheStartDate_ShouldThrow()
        {
            var (sut, store) = BuildSut();
            var absence = BuildAbsence(EnumEmployeeAbsenceType.Falta);
            absence.EndDate = absence.StartDate.AddDays(-1);

            await Assert.ThrowsAsync<InsertDatabaseException>(() => sut.CreateAsync(absence));

            Assert.Empty(store);
        }

        [Fact]
        public async Task CreateAsync_WithAnUnknownType_ShouldThrow()
        {
            var (sut, _) = BuildSut();
            var absence = BuildAbsence(EnumEmployeeAbsenceType.Falta);
            absence.Type = 99;

            await Assert.ThrowsAsync<InsertDatabaseException>(() => sut.CreateAsync(absence));
        }

        [Fact]
        public async Task Update_WithoutACid_ShouldKeepTheStoredOne()
        {
            EnsureEncryptionKeyInitialized();
            var stored = BuildAbsence(EnumEmployeeAbsenceType.Atestado);
            stored.Cid = SharedFunctions.Encrypt(PlainCid);
            var (sut, _) = BuildSut([stored]);

            var updated = await sut.UpdateAsync(new EmployeeAbsence
            {
                Id = stored.Id,
                EmployeeId = stored.EmployeeId,
                EnterpriseId = stored.EnterpriseId,
                Type = (int)EnumEmployeeAbsenceType.Atestado,
                StartDate = stored.StartDate,
                EndDate = stored.EndDate,
                IsJustified = false,
                IsActive = true
            });

            Assert.Equal(stored.Cid, updated.Cid);
            Assert.False(updated.IsJustified);
        }

        [Fact]
        public async Task Update_ChangingTheTypeAwayFromAtestado_ShouldDropTheStoredCid()
        {
            EnsureEncryptionKeyInitialized();
            var stored = BuildAbsence(EnumEmployeeAbsenceType.Atestado);
            stored.Cid = SharedFunctions.Encrypt(PlainCid);
            var (sut, _) = BuildSut([stored]);

            var updated = await sut.UpdateAsync(new EmployeeAbsence
            {
                Id = stored.Id,
                EmployeeId = stored.EmployeeId,
                EnterpriseId = stored.EnterpriseId,
                Type = (int)EnumEmployeeAbsenceType.Falta,
                StartDate = stored.StartDate,
                EndDate = stored.EndDate,
                IsJustified = false,
                IsActive = true
            });

            Assert.Null(updated.Cid);
        }

        [Fact]
        public async Task Delete_ShouldSoftDelete()
        {
            var stored = BuildAbsence(EnumEmployeeAbsenceType.Falta);
            var (sut, _) = BuildSut([stored]);

            var deleted = await sut.DeleteAsync(stored.Id);

            Assert.False(deleted.IsActive);
        }

        [Fact]
        public async Task CreateAsync_RefusingAVacation_LeavesTheLoadedAccrualUntouched()
        {
            var today = DateTime.UtcNow.Date;
            var employee = new Employee { Id = Guid.NewGuid(), HireDate = today.AddMonths(-18), IsActive = true };
            var accrual = new EmployeeVacationAccrual
            {
                Id = Guid.NewGuid(), EmployeeId = employee.Id, IsActive = true, EntitledDays = 30,
                AcquisitionStart = employee.HireDate, AcquisitionEnd = today.AddMonths(-6).AddDays(-1),
                ConcessionDeadline = today.AddMonths(6).AddDays(-1), Status = (int)EnumVacationAccrualStatus.Available
            };
            var booked = BuildAbsence(EnumEmployeeAbsenceType.Vacation);
            (booked.EmployeeId, booked.StartDate, booked.EndDate) = (employee.Id, today.AddDays(40), today.AddDays(53));
            var refused = BuildAbsence(EnumEmployeeAbsenceType.Vacation);
            (refused.EmployeeId, refused.StartDate, refused.EndDate) = (employee.Id, today.AddDays(60), today.AddDays(79));
            var (sut, _) = BuildSut([booked], accrual, employee);

            var error = await Assert.ThrowsAsync<InsertDatabaseException>(() => sut.CreateAsync(refused));

            Assert.Contains("Only 16 day(s) remain", error.Message);
            Assert.Equal((0, (int)EnumVacationAccrualStatus.Available), (accrual.ScheduledDays, accrual.Status));
        }

        [Theory]
        [InlineData(31, 40)]
        [InlineData(53, 60)]
        public async Task CreateAsync_AVacationSharingADayWithAStoredOneThatCarriesATime_IsRefused(int startsIn, int endsIn)
        {
            var today = DateTime.UtcNow.Date;
            var employee = new Employee { Id = Guid.NewGuid(), HireDate = today.AddMonths(-18), IsActive = true };
            var booked = BuildAbsence(EnumEmployeeAbsenceType.Vacation);
            (booked.EmployeeId, booked.StartDate, booked.EndDate) = (employee.Id, today.AddDays(40).AddHours(15), today.AddDays(53).AddHours(15));
            var requested = BuildAbsence(EnumEmployeeAbsenceType.Vacation);
            (requested.EmployeeId, requested.StartDate, requested.EndDate) = (employee.Id, today.AddDays(startsIn), today.AddDays(endsIn));
            var (sut, store) = BuildSut([booked], employee: employee);

            var error = await Assert.ThrowsAsync<InsertDatabaseException>(() => sut.CreateAsync(requested));

            Assert.Contains("overlaps", error.Message);
            Assert.Single(store);
        }

        private static EmployeeAbsence BuildAbsence(EnumEmployeeAbsenceType type)
        {
            return new EmployeeAbsence
            {
                Id = Guid.NewGuid(),
                EmployeeId = Guid.NewGuid(),
                EnterpriseId = Guid.NewGuid(),
                Type = (int)type,
                StartDate = new DateTime(2026, 7, 6, 0, 0, 0, DateTimeKind.Utc),
                EndDate = new DateTime(2026, 7, 8, 0, 0, 0, DateTimeKind.Utc),
                IsJustified = type != EnumEmployeeAbsenceType.Falta,
                IsActive = true
            };
        }

        private static (EmployeeAbsenceService sut, List<EmployeeAbsence> store) BuildSut(
            List<EmployeeAbsence>? stored = null, EmployeeVacationAccrual? accrual = null, Employee? employee = null)
        {
            var store = stored ?? [];
            var repository = new Mock<IRepository<EmployeeAbsence>>();

            repository.Setup(x => x.CreateAsync(It.IsAny<EmployeeAbsence>()))
                .ReturnsAsync((EmployeeAbsence absence) =>
                {
                    store.Add(absence);
                    return absence;
                });

            repository.Setup(x => x.ExecuteInTransactionAsync(It.IsAny<Func<Task<EmployeeAbsence>>>(), It.IsAny<CancellationToken>()))
                .Returns((Func<Task<EmployeeAbsence>> unit, CancellationToken _) => unit());

            repository.Setup(x => x.GetByIdAsync(It.IsAny<Guid>()))
                .ReturnsAsync((Guid id) => store.FirstOrDefault(x => x.Id == id)!);

            repository.Setup(x => x.Update(It.IsAny<EmployeeAbsence>()))
                .Returns((EmployeeAbsence absence) => absence);

            repository.Setup(x => x.CommitAsync(It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            repository.Setup(x => x.GetAllAsync(It.IsAny<Expression<Func<EmployeeAbsence, bool>>?>()))
                .ReturnsAsync((Expression<Func<EmployeeAbsence, bool>>? predicate) =>
                    predicate == null ? store.ToList() : store.Where(predicate.Compile()).ToList());

            List<EmployeeVacationAccrual> accrualStore = accrual == null ? [] : [accrual];
            var accruals = new Mock<IRepository<EmployeeVacationAccrual>>();
            accruals.Setup(x => x.GetAllAsync(It.IsAny<Expression<Func<EmployeeVacationAccrual, bool>>?>()))
                .ReturnsAsync((Expression<Func<EmployeeVacationAccrual, bool>>? predicate) =>
                    predicate == null ? accrualStore.ToList() : accrualStore.Where(predicate.Compile()).ToList());

            var employees = new Mock<IRepository<Employee>>();
            employees.Setup(x => x.GetByIdAsync(It.IsAny<Guid>())).ReturnsAsync(employee!);

            return (new EmployeeAbsenceService(repository.Object, accruals.Object, employees.Object), store);
        }

        private static FieldInfo? EncryptionKeyField()
        {
            return typeof(SharedFunctions)
                .GetField("_encryptionKey", BindingFlags.NonPublic | BindingFlags.Static);
        }

        /// <summary>
        /// SharedFunctions.Initialize needs a service provider these tests have no business
        /// building, so the AES key is seeded directly — the same trick StorageObjectKeyValidationTests uses.
        /// </summary>
        private static void EnsureEncryptionKeyInitialized()
        {
            var encryptionField = EncryptionKeyField();
            if (encryptionField == null)
                return;

            if (!string.IsNullOrWhiteSpace(encryptionField.GetValue(null) as string))
                return;

            var keyBytes = Enumerable.Range(1, 32).Select(index => (byte)index).ToArray();
            encryptionField.SetValue(null, Convert.ToBase64String(keyBytes));
        }
    }
}
