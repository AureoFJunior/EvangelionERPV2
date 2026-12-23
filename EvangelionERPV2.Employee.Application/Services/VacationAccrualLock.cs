using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Repositories;

namespace EvangelionERPV2.EmployeeModule.Application.Services
{
    internal static class VacationAccrualLock
    {
        /// <summary>Locks every active accrual of one employee, oldest first so two callers never cross.</summary>
        public static async Task LockAccrualsAsync(this IRepository<EmployeeVacationAccrual> accruals, Guid employeeId)
        {
            var rows = await accruals.GetAllAsync(x => x.IsActive == true && x.EmployeeId == employeeId);
            foreach (var row in rows.OrderBy(x => x.AcquisitionStart))
                await accruals.LockForUpdateAsync(row.Id);
        }
    }
}
