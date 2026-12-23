using EvangelionERPV2.EmployeeModule.Application.Interface;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Exceptions;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Utils;

namespace EvangelionERPV2.EmployeeModule.Application.Services
{
    public class EmployeeAbsenceService : IEmployeeAbsenceService<EmployeeAbsence>
    {
        private readonly IRepository<EmployeeAbsence> _absenceRepository;
        private readonly IRepository<EmployeeVacationAccrual> _accrualRepository;
        private readonly IRepository<Employee> _employeeRepository;

        public EmployeeAbsenceService(
            IRepository<EmployeeAbsence> absenceRepository,
            IRepository<EmployeeVacationAccrual> accrualRepository,
            IRepository<Employee> employeeRepository)
        {
            _absenceRepository = absenceRepository;
            _accrualRepository = accrualRepository;
            _employeeRepository = employeeRepository;
        }

        public async Task<EmployeeAbsence> CreateAsync(EmployeeAbsence absence, string? plainCid = null)
        {
            if (absence == null)
                throw new InsertDatabaseException($"{nameof(EmployeeAbsence)} is null.");

            try
            {
                Normalize(absence);

                absence.Id = Guid.NewGuid();
                absence.Cid = ProtectCid(absence.Type, plainCid);

                return await _absenceRepository.ExecuteInTransactionAsync(async () =>
                {
                    await _accrualRepository.LockAccrualsAsync(_employeeRepository, absence.EmployeeId);

                    if (IsVacation(absence))
                        await ReserveVacationAsync(absence);

                    EmployeeAbsence includedAbsence = await _absenceRepository.CreateAsync(absence);
                    await _absenceRepository.CommitAsync();

                    await RecountAccrualsAsync(absence.EmployeeId);

                    return includedAbsence;
                });
            }
            catch (InsertDatabaseException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InsertDatabaseException("Unexpected error while creating employee absence.", ex);
            }
        }

        public async Task<EmployeeAbsence> UpdateAsync(EmployeeAbsence absence, string? plainCid = null)
        {
            if (absence == null)
                throw new InsertDatabaseException($"{nameof(EmployeeAbsence)} is null.");

            try
            {
                Normalize(absence);

                return await _absenceRepository.ExecuteInTransactionAsync(async () =>
                {
                    EmployeeAbsence existentAbsence = await LoadLockedAsync(absence.Id);

                    if (IsVacation(absence))
                        await ReserveVacationAsync(absence, existentAbsence);

                    absence.Cid = string.IsNullOrWhiteSpace(plainCid)
                        ? (absence.Type == (int)EnumEmployeeAbsenceType.Atestado ? existentAbsence.Cid : null)
                        : ProtectCid(absence.Type, plainCid);

                    absence.UpdatedAt = DateTime.UtcNow;
                    EmployeeAbsence updatedAbsence = _absenceRepository.Update(absence);
                    await _absenceRepository.CommitAsync();

                    await RecountAccrualsAsync(existentAbsence.EmployeeId);

                    return updatedAbsence;
                });
            }
            catch (NotFoundDatabaseException)
            {
                throw;
            }
            catch (InsertDatabaseException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InsertDatabaseException("Unexpected error while updating employee absence.", ex);
            }
        }

        public async Task<EmployeeAbsence> DeleteAsync(Guid id)
        {
            try
            {
                return await _absenceRepository.ExecuteInTransactionAsync(async () =>
                {
                    EmployeeAbsence absence = await LoadLockedAsync(id);

                    absence.IsActive = false;
                    absence.UpdatedAt = DateTime.UtcNow;
                    EmployeeAbsence deletedAbsence = _absenceRepository.Update(absence);
                    await _absenceRepository.CommitAsync();

                    await RecountAccrualsAsync(absence.EmployeeId);

                    return deletedAbsence;
                });
            }
            catch (NotFoundDatabaseException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InsertDatabaseException("Unexpected error while deleting employee absence.", ex);
            }
        }

        private static bool IsVacation(EmployeeAbsence absence) => absence.Type == (int)EnumEmployeeAbsenceType.Vacation;

        /// <summary>
        /// Queues behind every other change to the employee's days, then reads the absence they left.
        /// </summary>
        private async Task<EmployeeAbsence> LoadLockedAsync(Guid id)
        {
            var absence = Require(await _absenceRepository.GetByIdAsync(id));
            await _accrualRepository.LockAccrualsAsync(_employeeRepository, absence.EmployeeId);
            return Require(await _absenceRepository.GetByIdAsync(id));

            static EmployeeAbsence Require(EmployeeAbsence? found) =>
                found is { IsActive: true }
                    ? found
                    : throw new NotFoundDatabaseException($"{nameof(EmployeeAbsence)} was not found in database.");
        }

        /// <summary>
        /// Refuses days another férias already takes, and more days than the accrual that pays for them has
        /// left, or that no accrual can pay for. A stored férias may always keep or give back the days it holds.
        /// </summary>
        private async Task ReserveVacationAsync(EmployeeAbsence absence, EmployeeAbsence? stored = null)
        {
            var others = (await _absenceRepository.GetAllAsync(
                    x => x.IsActive == true && x.Id != absence.Id && x.EmployeeId == absence.EmployeeId))
                .ToList();

            if (others.Any(x => IsVacation(x) && x.StartDate.Date <= absence.EndDate.Date && x.EndDate.Date >= absence.StartDate.Date))
                throw new InsertDatabaseException("The férias period overlaps another period already scheduled for this employee.");

            var days = EmployeeVacationService.DaysOf(absence);

            var accruals = await PayingAccrualsAsync(absence, others);

            var staysInsideStored = stored != null && IsVacation(stored)
                && absence.StartDate.Date >= stored.StartDate.Date && absence.EndDate.Date <= stored.EndDate.Date;
            if (accruals.Count == 0 && !staysInsideStored)
                throw new InsertDatabaseException(
                    "The férias period starts outside every open período concessivo of this employee, so no período aquisitivo can pay for it.");

            foreach (var accrual in accruals)
            {
                if (stored != null && EmployeeVacationService.SpendsDaysOf(accrual, stored) && days <= EmployeeVacationService.DaysOf(stored))
                    continue;

                if (days > accrual.RemainingDays)
                    throw new InsertDatabaseException($"Only {Math.Max(0, accrual.RemainingDays)} day(s) remain on this período aquisitivo.");
            }
        }

        /// <summary>
        /// The accruals whose período concessivo the férias starts in, including one the next ledger refresh
        /// would create. A lapsed accrual pays for nothing.
        /// </summary>
        private async Task<List<EmployeeVacationAccrual>> PayingAccrualsAsync(EmployeeAbsence absence, List<EmployeeAbsence> others)
        {
            var rows = (await _accrualRepository.GetAllAsync(x => x.IsActive == true && x.EmployeeId == absence.EmployeeId)).ToList();
            var employee = await _employeeRepository.GetByIdAsync(absence.EmployeeId)
                ?? throw new NotFoundDatabaseException($"{nameof(Employee)} was not found in database.");

            var open = rows
                .Where(x => x.Status != (int)EnumVacationAccrualStatus.Lapsed)
                .Select(x => Recounted(x.AcquisitionStart, x.AcquisitionEnd, x.SoldDays, others));
            var missing = EmployeeVacationService.AcquisitionPeriods(employee, DateTime.UtcNow.Date)
                .Where(period => rows.All(x => x.AcquisitionStart != period.Start))
                .Select(period => Recounted(period.Start, period.End, soldDays: 0, others));

            return open.Concat(missing).Where(x => EmployeeVacationService.SpendsDaysOf(x, absence)).ToList();
        }

        /// <summary>What an accrual comes to under these absences, worked out on a copy nobody saves.</summary>
        private static EmployeeVacationAccrual Recounted(DateTime start, DateTime end, int soldDays, List<EmployeeAbsence> absences)
        {
            var copy = new EmployeeVacationAccrual { AcquisitionStart = start, SoldDays = soldDays };
            EmployeeVacationService.Reconcile(copy, end, absences, DateTime.UtcNow.Date);
            return copy;
        }

        private async Task<List<EmployeeVacationAccrual>> OpenAccrualsAsync(Guid employeeId) =>
            (await _accrualRepository.GetAllAsync(
                x => x.IsActive == true && x.EmployeeId == employeeId && x.Status != (int)EnumVacationAccrualStatus.Lapsed))
            .ToList();

        /// <summary>
        /// Brings the locked accruals up to date with the absences just written, the way a ledger refresh
        /// would. An employee without accruals gets them, already counted, on the first refresh.
        /// </summary>
        private async Task RecountAccrualsAsync(Guid employeeId)
        {
            var accruals = await OpenAccrualsAsync(employeeId);
            if (accruals.Count == 0)
                return;

            var absences = (await _absenceRepository.GetAllAsync(x => x.IsActive == true && x.EmployeeId == employeeId)).ToList();
            var now = DateTime.UtcNow;

            foreach (var accrual in accruals)
            {
                EmployeeVacationService.Reconcile(accrual, accrual.AcquisitionEnd, absences, now.Date);
                accrual.UpdatedAt = now;
            }

            _accrualRepository.UpdateRange(accruals);
            await _accrualRepository.CommitAsync();
        }

        /// <summary>
        /// Server-side invariants for the fields payroll does arithmetic on. The validator checks
        /// the same things at the edge; these are re-checked here because a wrong day range does
        /// not fail loudly — it silently mispays someone.
        /// </summary>
        private static void Normalize(EmployeeAbsence absence)
        {
            if (absence.EmployeeId == Guid.Empty)
                throw new InsertDatabaseException("Employee absence must belong to an employee.");

            if (!Enum.IsDefined(typeof(EnumEmployeeAbsenceType), absence.Type))
                throw new InsertDatabaseException("Employee absence type is invalid.");

            absence.StartDate = absence.StartDate.Date;
            absence.EndDate = absence.EndDate.Date;

            if (absence.EndDate < absence.StartDate)
                throw new InsertDatabaseException("Employee absence end date cannot be before the start date.");

            absence.Reason = string.IsNullOrWhiteSpace(absence.Reason) ? null : absence.Reason.Trim();
        }

        /// <summary>
        /// Encrypts a diagnosis code with the same AES helper the rest of the codebase uses for
        /// sensitive values, and refuses to persist the row when that fails.
        /// </summary>
        private static string? ProtectCid(int type, string? plainCid)
        {
            if (string.IsNullOrWhiteSpace(plainCid))
                return null;

            if (type != (int)EnumEmployeeAbsenceType.Atestado)
                throw new InsertDatabaseException("A diagnosis code can only be recorded on an atestado.");

            var encrypted = SharedFunctions.Encrypt(plainCid.Trim());
            if (string.IsNullOrWhiteSpace(encrypted))
                throw new InsertDatabaseException("Employee absence diagnosis code could not be encrypted.");

            return encrypted;
        }
    }
}
