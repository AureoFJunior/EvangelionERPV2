using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using EvangelionERPV2.PdvModule.Application.Interface;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Enums;
using EvangelionERPV2.Shared.Repositories;
using EvangelionERPV2.Shared.Security;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.Web.Security;
using Microsoft.Extensions.Configuration;
using Moq;

namespace EvangelionERPV2.Test.Security
{
    public class PdvApprovalServiceTests
    {
        private const string Pin = "482913";
        private static readonly RSA Rsa = RSA.Create(4096);

        private readonly Guid _enterpriseId = Guid.NewGuid();
        private readonly PdvTerminal _terminal;
        private readonly User _supervisor;
        private readonly List<PdvOverrideAudit> _stored = [];
        private readonly InMemoryAttemptLimiter _attempts = new();

        public PdvApprovalServiceTests()
        {
            _terminal = PdvTerminal.Enroll(_enterpriseId, "CAIXA-01", "credential");
            _supervisor = new User
            {
                Id = Guid.NewGuid(),
                EnterpriseId = _enterpriseId,
                AccessLevel = (short)EnumAccessLevel.Supervisor,
                IsActive = true,
                PdvPinVerifier = Pbkdf2Verifier.Create(Pin)
            };
        }

        [Fact]
        public void TheDiscountPermissionTheSaleChecks_IsTheOneSupervisorsHold() =>
            Assert.Equal(RbacPermissions.Pdv.OverrideDiscount, PdvSaleAuthority.OverrideDiscountPermission);

        [Fact]
        public async Task ACorrectPin_IsApproved_AndBoundToTheClaim()
        {
            var claim = Claim();
            var (approval, _) = await Service().VerifyPinAsync(claim, Pin);

            Assert.True(PdvApprovalService.Approves(approval, claim));
            Assert.False(PdvApprovalService.Approves(approval, claim with { ClientSaleId = Guid.NewGuid() }));
            Assert.False(PdvApprovalService.Approves(approval, claim with { Amount = claim.Amount + 1 }));
            Assert.False(PdvApprovalService.Approves(approval, claim with { Permission = RbacPermissions.Pdv.VoidItem }));
        }

        [Fact]
        public async Task AResentApproval_IsRecordedOnce_AndKeepsItsFirstOutcome()
        {
            var claim = Claim();
            await Service().VerifyPinAsync(claim, "000000");
            var (approval, wasAlreadyRecorded) = await Service().VerifyPinAsync(claim, Pin);

            Assert.True(wasAlreadyRecorded);
            Assert.Equal((int)EnumPdvApprovalOutcome.PinRefused, approval.Outcome);
            Assert.Single(_stored);
        }

        [Fact]
        public async Task OnlineAndOfflineAttempts_ShareOneLimit_AndPastItThePinIsNotTested()
        {
            for (var i = 0; i < 3; i++)
                await Service().VerifyPinAsync(Claim(), "000000");
            for (var i = 0; i < 2; i++)
            {
                var wrong = Claim();
                await Service().VerifyProofAsync(wrong, Seal(wrong, pin: "000000"));
            }

            var (online, _) = await Service().VerifyPinAsync(Claim(), Pin);
            var offlineClaim = Claim();
            var (offline, _) = await Service().VerifyProofAsync(offlineClaim, Seal(offlineClaim));

            Assert.Equal((int)EnumPdvApprovalOutcome.Unverified, online.Outcome);
            Assert.Equal((int)EnumPdvApprovalOutcome.Unverified, offline.Outcome);
        }

        [Fact]
        public async Task CorrectPins_DoNotUseUpTheTerminalsAttempts()
        {
            for (var i = 0; i < 10; i++)
            {
                var (approval, _) = await Service().VerifyPinAsync(Claim(), Pin);
                Assert.True(approval.Succeeded);
            }
        }

        [Fact]
        public async Task ACorrectPin_DoesNotForgetTheSupervisorsEarlierFailures()
        {
            var otherTill = PdvTerminal.Enroll(_enterpriseId, "CAIXA-02", "credential");
            for (var i = 0; i < 4; i++)
                await Service().VerifyPinAsync(Claim(), "000000");

            var (approved, _) = await Service().VerifyPinAsync(Claim() with { Terminal = otherTill }, Pin);
            await Service().VerifyPinAsync(Claim() with { Terminal = otherTill }, "000000");
            var (refused, _) = await Service().VerifyPinAsync(Claim() with { Terminal = otherTill }, Pin);

            Assert.True(approved.Succeeded);
            Assert.Equal((int)EnumPdvApprovalOutcome.Unverified, refused.Outcome);
        }

        [Fact]
        public async Task AMatchingOfflineProof_IsApproved()
        {
            var claim = Claim();
            var (approval, _) = await Service().VerifyProofAsync(claim, Seal(claim));

            Assert.True(PdvApprovalService.Approves(approval, claim));
        }

        [Theory]
        [InlineData("caixa-01")]
        [InlineData(" CAIXA-01 ")]
        public async Task AnOfflineProofNamingTheTillAsItLoggedIn_IsApproved(string terminalId)
        {
            var claim = Claim();
            var proof = Encrypt(Proof(claim, Pin) with { TerminalId = terminalId });
            var (approval, _) = await Service().VerifyProofAsync(claim, proof);

            Assert.True(PdvApprovalService.Approves(approval, claim));
        }

        [Theory]
        [InlineData("approval")]
        [InlineData("terminal")]
        [InlineData("supervisor")]
        [InlineData("sale")]
        [InlineData("action")]
        [InlineData("amount")]
        [InlineData("gross")]
        [InlineData("time")]
        public async Task AnOfflineProofForAnythingElse_StaysUnverified(string field)
        {
            var claim = Claim();
            var sealedFor = Proof(claim, Pin);
            sealedFor = field switch
            {
                "approval" => sealedFor with { ApprovalId = Guid.NewGuid() },
                "terminal" => sealedFor with { TerminalId = "caixa-02" },
                "supervisor" => sealedFor with { SupervisorId = Guid.NewGuid() },
                "sale" => sealedFor with { SaleId = Guid.NewGuid() },
                "action" => sealedFor with { Action = RbacPermissions.Pdv.VoidItem },
                "amount" => sealedFor with { Amount = 999m },
                "gross" => sealedFor with { ApprovedGross = 137.89m },
                _ => sealedFor with { OccurredAt = sealedFor.OccurredAt - 60 }
            };

            var (approval, _) = await Service().VerifyProofAsync(claim, Encrypt(sealedFor));

            Assert.Equal((int)EnumPdvApprovalOutcome.Unverified, approval.Outcome);
            Assert.Empty(_attempts.Counts);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not base64")]
        [InlineData("AAAA")]
        public async Task AMissingOrUnreadableProof_StaysUnverified(string? proof)
        {
            var (approval, _) = await Service().VerifyProofAsync(Claim(), proof);

            Assert.False(approval.Succeeded);
            Assert.Equal((int)EnumPdvApprovalOutcome.Unverified, approval.Outcome);
        }

        [Fact]
        public async Task WithoutAConfiguredKey_NothingIsPublished_AndProofsStayUnverified()
        {
            var service = Service(ApprovalKey(null));
            var claim = Claim();

            Assert.Null(service.PublicKey);
            Assert.False((await service.VerifyProofAsync(claim, Seal(claim))).Approval.Succeeded);
        }

        [Fact]
        public async Task ACallerWithoutATerminal_IsNeverApproved()
        {
            var (approval, _) = await Service().VerifyPinAsync(Claim() with { Terminal = null }, Pin);

            Assert.False(approval.Succeeded);
        }

        [Fact]
        public async Task AnOfflineProofFromACallerWithoutATerminal_StaysUnverified()
        {
            var claim = Claim();
            var (approval, _) = await Service().VerifyProofAsync(claim with { Terminal = null }, Seal(claim));

            Assert.Equal((int)EnumPdvApprovalOutcome.Unverified, approval.Outcome);
        }

        [Fact]
        public async Task ASupervisorWhoIsInactiveOrLacksThePermission_CannotApprove()
        {
            _supervisor.IsActive = false;
            Assert.False((await Service().VerifyPinAsync(Claim(), Pin)).Approval.Succeeded);

            _supervisor.IsActive = true;
            _supervisor.AccessLevel = (short)EnumAccessLevel.Employee;
            Assert.False((await Service().VerifyPinAsync(Claim(), Pin)).Approval.Succeeded);

            _supervisor.AccessLevel = (short)EnumAccessLevel.Supervisor;
            _supervisor.EnterpriseId = Guid.NewGuid();
            Assert.False((await Service().VerifyPinAsync(Claim(), Pin)).Approval.Succeeded);
        }

        [Fact]
        public async Task AKeySmallerThan4096Bits_IsRefused_AndProofsStayUnverified()
        {
            using var small = RSA.Create(3072);
            using var key = ApprovalKey(small);
            var claim = Claim();
            var proof = Convert.ToBase64String(small.Encrypt(Serialize(Proof(claim, Pin)), RSAEncryptionPadding.OaepSHA256));

            Assert.Null(key.PublicKey);
            var (approval, _) = await Service(key).VerifyProofAsync(claim, proof);
            Assert.Equal((int)EnumPdvApprovalOutcome.Unverified, approval.Outcome);
        }

        [Fact]
        public async Task AProofLongerThanTheKeyAllows_StaysUnverified()
        {
            var claim = Claim();
            var (approval, _) = await Service().VerifyProofAsync(claim, Seal(claim) + "AAAA");

            Assert.Equal((int)EnumPdvApprovalOutcome.Unverified, approval.Outcome);
            Assert.Empty(_attempts.Counts);
        }

        [Fact]
        public void AProofForTheLongestTerminalName_FitsA4096BitKey()
        {
            using var rsa = RSA.Create(4096);
            var proof = Proof(Claim(), "123456789012") with { TerminalId = new string('A', 64), Amount = 9999999999.99m, ApprovedGross = 9999999999.99m };

            rsa.Encrypt(Serialize(proof), RSAEncryptionPadding.OaepSHA256);
        }

        private PdvApprovalClaim Claim() => new(
            _enterpriseId, Guid.NewGuid(), _terminal, Guid.NewGuid(), _supervisor.Id, Guid.NewGuid(),
            RbacPermissions.Pdv.OverrideDiscount, 12.50m, 137.90m, DateTime.UtcNow);

        private static PdvApprovalProof Proof(PdvApprovalClaim claim, string pin) => new(
            claim.ApprovalId, claim.Terminal!.TerminalId, claim.SupervisorUserId, claim.ClientSaleId, claim.Permission,
            claim.Amount, claim.ApprovedGross, new DateTimeOffset(claim.OccurredAt).ToUnixTimeSeconds(), pin);

        private static string Seal(PdvApprovalClaim claim, string pin = Pin) => Encrypt(Proof(claim, pin));

        private static byte[] Serialize(PdvApprovalProof proof) =>
            JsonSerializer.SerializeToUtf8Bytes(proof, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        private static string Encrypt(PdvApprovalProof proof) =>
            Convert.ToBase64String(Rsa.Encrypt(Serialize(proof), RSAEncryptionPadding.OaepSHA256));

        internal static PdvApprovalKey ApprovalKey(RSA? rsa)
        {
            var secretName = rsa == null ? null : $"pdv-approval-key-{Guid.NewGuid():N}";
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Pdv:ApprovalPrivateKey"] = secretName
            }).Build();

            var secrets = new Mock<IAmazonSecretsManager>();
            secrets.Setup(x => x.GetSecretValueAsync(It.IsAny<GetSecretValueRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new GetSecretValueResponse { SecretString = Convert.ToBase64String(rsa!.ExportPkcs8PrivateKey()) });

            return new PdvApprovalKey(new AWSKMSKeyProvider(secrets.Object, configuration), configuration);
        }

        private PdvApprovalService Service(PdvApprovalKey? key = null)
        {
            var approvals = new Mock<IRepository<PdvOverrideAudit>>();
            approvals.Setup(x => x.GetAllAsync(It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<Expression<Func<PdvOverrideAudit, bool>>>()))
                .ReturnsAsync((int? _, int? _, Expression<Func<PdvOverrideAudit, bool>> predicate) => _stored.Where(predicate.Compile()).ToList());
            approvals.Setup(x => x.CreateAsync(It.IsAny<PdvOverrideAudit>()))
                .ReturnsAsync((PdvOverrideAudit approval) => { _stored.Add(approval); return approval; });

            var users = new Mock<IRepository<User>>();
            users.Setup(x => x.GetAllAsync(It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<Expression<Func<User, bool>>>()))
                .ReturnsAsync((int? _, int? _, Expression<Func<User, bool>> predicate) => new[] { _supervisor }.Where(predicate.Compile()).ToList());

            return new PdvApprovalService(
                approvals.Object, users.Object, ControllerPolicyTestHelper.RolePermissionEvaluator(), _attempts, key ?? ApprovalKey(Rsa));
        }
    }
}
