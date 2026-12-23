using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Repositories;

namespace EvangelionERPV2.EmployeeModule.Application.Services
{
    internal static class VacationAccrualLock
    {
        /// <summary>
        /// Locks the employee, then every active accrual, oldest first so two callers never cross. The
        /// employee row also covers one without accruals, and keeps a new accrual from appearing unlocked.
        /// </summary>
        public static async Task LockAccrualsAsync(
            this IRepository<EmployeeVacationAccrual> accruals, IRepository<Employee> employees, Guid employeeId)
        {
            await employees.LockForUpdateAsync(employeeId);

            var rows = await accruals.GetAllAsync(x => x.IsActive == true && x.EmployeeId == employeeId);
            foreach (var row in rows.OrderBy(x => x.AcquisitionStart))
                await accruals.LockForUpdateAsync(row.Id);
        }
    }
}
