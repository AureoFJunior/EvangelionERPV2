using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Security;
using EvangelionERPV2.Shared.Utils;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace EvangelionERPV2.Web.Security
{
    /// <summary>One approval as a till describes it. <c>Terminal</c> is the till its token was issued to.</summary>
    public sealed record PdvApprovalClaim(
        Guid EnterpriseId,
        Guid ApprovalId,
        PdvTerminal? Terminal,
        Guid OperatorUserId,
        Guid SupervisorUserId,
        Guid ClientSaleId,
        string Permission,
        decimal Amount,
        decimal ApprovedGross,
        DateTime OccurredAt);

    /// <summary>
    /// Decides supervisor approvals on the server and records each one once. Nothing a till says
    /// about the outcome is used.
    /// </summary>
    public sealed class PdvApprovalService
    {
        private const int MaxAttempts = 5;
        private static readonly TimeSpan AttemptWindow = TimeSpan.FromMinutes(15);

        private readonly IRepository<PdvOverrideAudit> _approvals;
        private readonly IRepository<User> _users;
        private readonly IPermissionEvaluator _permissions;
        private readonly IAttemptLimiter _attempts;
        private readonly PdvApprovalKey _key;

        public PdvApprovalService(
            IRepository<PdvOverrideAudit> approvals,
            IRepository<User> users,
            IPermissionEvaluator permissions,
            IAttemptLimiter attempts,
            PdvApprovalKey key)
        {
            _approvals = approvals;
            _users = users;
            _permissions = permissions;
            _attempts = attempts;
            _key = key;
        }

        public string? PublicKey => _key.PublicKey;

        /// <summary>A PIN typed at an online till.</summary>
        public Task<(PdvOverrideAudit Approval, bool WasAlreadyRecorded)> VerifyPinAsync(PdvApprovalClaim claim, string pin) =>
            RecordAsync(claim, () => pin);

        /// <summary>An approval given offline, with the encrypted proof the till kept, if it kept one.</summary>
        public Task<(PdvOverrideAudit Approval, bool WasAlreadyRecorded)> VerifyProofAsync(PdvApprovalClaim claim, string? proof) =>
            RecordAsync(claim, () => _key.Open(proof) is { } opened && Describes(opened, claim) ? opened.Pin : null);

        /// <summary>Whether a recorded approval is the verified answer to exactly this claim.</summary>
        public static bool Approves(PdvOverrideAudit approval, PdvApprovalClaim claim) =>
            approval.Outcome == (int)EnumPdvApprovalOutcome.Approved
            && approval.TerminalId == claim.Terminal?.TerminalId
            && approval.SupervisorUserId == claim.SupervisorUserId
            && approval.ClientSaleId == claim.ClientSaleId
            && approval.Permission == claim.Permission
            && approval.Amount == claim.Amount
            && approval.ApprovedGross == claim.ApprovedGross;

        private static bool Describes(PdvApprovalProof proof, PdvApprovalClaim claim) =>
            proof.ApprovalId == claim.ApprovalId
            && claim.Terminal is { } terminal
            && string.Equals(proof.TerminalId?.Trim(), terminal.TerminalId, StringComparison.OrdinalIgnoreCase)
            && proof.SupervisorId == claim.SupervisorUserId
            && proof.SaleId == claim.ClientSaleId
            && proof.Action == claim.Permission
            && proof.Amount == claim.Amount
            && proof.ApprovedGross == claim.ApprovedGross
            && proof.OccurredAt == ToUnixSeconds(claim.OccurredAt);

        private static long ToUnixSeconds(DateTime value) =>
            new DateTimeOffset(value.Kind == DateTimeKind.Local ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc)).ToUnixTimeSeconds();

        private async Task<(PdvOverrideAudit, bool)> RecordAsync(PdvApprovalClaim claim, Func<string?> readPin)
        {
            if (await FindAsync(claim) is { } existing)
                return (existing, true);

            var outcome = await JudgeAsync(claim, readPin());
            var approval = PdvOverrideAudit.Record(
                claim.EnterpriseId,
                claim.ApprovalId,
                claim.SupervisorUserId,
                claim.OperatorUserId,
                claim.Terminal?.TerminalId ?? string.Empty,
                claim.ClientSaleId,
                claim.Permission,
                outcome,
                claim.OccurredAt,
                claim.Amount,
                claim.ApprovedGross);

            try
            {
                await _approvals.CreateAsync(approval);
                await _approvals.CommitAsync();
            }
            catch (DbUpdateException)
            {
                _approvals.DetachEntity(approval);
                if (await FindAsync(claim) is not { } winner)
                    throw;

                return (winner, true);
            }

            Log.Logger.Information(
                "PDV approval recorded. TerminalId={TerminalId} Permission={Permission} Outcome={Outcome}",
                approval.TerminalId, approval.Permission, outcome);

            return (approval, false);
        }

        private async Task<EnumPdvApprovalOutcome> JudgeAsync(PdvApprovalClaim claim, string? pin)
        {
            if (string.IsNullOrEmpty(pin) || claim.Terminal == null)
                return EnumPdvApprovalOutcome.Unverified;

            var terminalKey = $"pdv-pin:terminal:{claim.Terminal.Id:N}";
            if (!await _attempts.TryTakeAsync(terminalKey, MaxAttempts, AttemptWindow))
                return EnumPdvApprovalOutcome.Unverified;

            var supervisor = await FindSupervisorAsync(claim);
            if (supervisor == null)
                return EnumPdvApprovalOutcome.Unverified;

            var supervisorKey = $"pdv-pin:supervisor:{supervisor.Id:N}";
            if (!await _attempts.TryTakeAsync(supervisorKey, MaxAttempts, AttemptWindow))
                return EnumPdvApprovalOutcome.Unverified;

            if (!Pbkdf2Verifier.Verify(pin, supervisor.PdvPinVerifier))
                return EnumPdvApprovalOutcome.PinRefused;

            await _attempts.RefundAsync(terminalKey);
            await _attempts.RefundAsync(supervisorKey);
            return EnumPdvApprovalOutcome.Approved;
        }

        private async Task<User?> FindSupervisorAsync(PdvApprovalClaim claim)
        {
            var supervisor = (await _users.GetAllAsync(1, 1, user =>
                user.Id == claim.SupervisorUserId
                && user.EnterpriseId == claim.EnterpriseId
                && user.IsActive == true
                && !user.MustChangePassword
                && user.PdvPinVerifier != null)).FirstOrDefault();

            if (supervisor == null)
                return null;

            var granted = await _permissions.GrantedAsync([supervisor]);
            return PdvTokenScope.PermissionsIn(granted[supervisor.Id]).Contains(claim.Permission) ? supervisor : null;
        }

        private async Task<PdvOverrideAudit?> FindAsync(PdvApprovalClaim claim) =>
            (await _approvals.GetAllAsync(1, 1, approval =>
                approval.EnterpriseId == claim.EnterpriseId && approval.ClientOverrideId == claim.ApprovalId)).FirstOrDefault();
    }
}
