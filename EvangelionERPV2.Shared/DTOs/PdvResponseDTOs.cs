namespace EvangelionERPV2.Shared.DTOs
{
    public sealed class CashSessionDTO
    {
        public Guid Id { get; set; }

        /// <summary>
        /// The id the terminal minted for this shift, which is the only key that closes it.
        /// </summary>
        public Guid ClientSessionId { get; set; }
        public string TerminalId { get; set; } = string.Empty;
        public Guid UserId { get; set; }
        public DateTime OpenedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public decimal OpeningFloat { get; set; }
        public decimal? CountedAmount { get; set; }
        public decimal? ExpectedAmount { get; set; }
        public decimal? Difference { get; set; }
        public int Status { get; set; }
    }

    /// <summary>
    /// An enrolled till, as a backoffice screen may see it.
    /// </summary>
    /// <remarks>
    /// Deliberately not the entity. <c>PdvTerminal.CredentialVerifier</c> is a PBKDF2 verifier and
    /// has no business leaving the server, so this carries identity and status and nothing else.
    /// </remarks>
    public sealed class PdvTerminalDTO
    {
        public Guid Id { get; set; }
        public string TerminalId { get; set; } = string.Empty;
        public bool IsRevoked { get; set; }

        /// <summary>Last successful terminal authentication. Null means it has never logged in.</summary>
        public DateTime? LastSeenAt { get; set; }

        public DateTime EnrolledAt { get; set; }
    }

    /// <summary>One supervisor override attempted at a till, successful or refused.</summary>
    public sealed class PdvOverrideAuditDTO
    {
        public Guid Id { get; set; }
        public string TerminalId { get; set; } = string.Empty;
        public Guid SupervisorUserId { get; set; }
        public Guid OperatorUserId { get; set; }
        public string Permission { get; set; } = string.Empty;
        public decimal Amount { get; set; }

        /// <summary>True only when the server itself verified the supervisor's approval.</summary>
        public bool Succeeded { get; set; }

        /// <summary><see cref="Enums.EnumPdvApprovalOutcome"/>.</summary>
        public int Outcome { get; set; }
        public DateTime OccurredAt { get; set; }
    }

    /// <summary>
    /// The fiscal document for one till sale, as the terminal needs it to print.
    /// </summary>
    public sealed class PdvFiscalDocumentDTO
    {
        public string AccessKey { get; set; } = string.Empty;
        public string Number { get; set; } = string.Empty;
        public string Series { get; set; } = string.Empty;

        /// <summary><see cref="Entities.NFeStatus"/>.</summary>
        public int Status { get; set; }

        /// <summary>The consumer QR payload. Empty until the note is authorised.</summary>
        public string QrCode { get; set; } = string.Empty;

        public string UrlChave { get; set; } = string.Empty;

        /// <summary>True when this was issued off-line (tpEmis 9) and still owes SEFAZ a transmission.</summary>
        public bool IsContingency { get; set; }

        /// <summary>xMotivo, so an operator sees why rather than a status number.</summary>
        public string XMotivo { get; set; } = string.Empty;
    }

    public sealed class CashMovementDTO
    {
        public Guid Id { get; set; }
        public Guid CashSessionId { get; set; }
        public int Type { get; set; }
        public decimal Amount { get; set; }
        public string? Reason { get; set; }
        public Guid UserId { get; set; }
        public Guid? ReferenceId { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    /// <summary>Tendered total for one payment method across a session.</summary>
    public sealed class PdvTenderTotalDTO
    {
        public int Method { get; set; }
        public decimal Amount { get; set; }
        public int SaleCount { get; set; }
    }

    /// <summary>
    /// The X-reading while a session is open, and the Z-reading once it is closed.
    /// </summary>
    public sealed class CashSessionSummaryDTO
    {
        public CashSessionDTO Session { get; set; } = new();
        public int SaleCount { get; set; }
        public decimal GrossSales { get; set; }
        public decimal TotalDiscount { get; set; }
        public decimal TotalSurcharge { get; set; }
        public decimal CashIn { get; set; }
        public decimal CashOut { get; set; }

        /// <summary>Null while the session is open and uncounted. See the remarks on this type.</summary>
        public decimal? ExpectedCash { get; set; }

        public IEnumerable<PdvTenderTotalDTO> Tenders { get; set; } = [];
        public IEnumerable<CashMovementDTO> Movements { get; set; } = [];
    }

    /// <summary>What the server did with one synced sale.</summary>
    public sealed class PdvSaleSyncResultDTO
    {
        /// <summary>Echoed back so a batch response can be matched to the outbox rows that produced it.</summary>
        public Guid ClientSaleId { get; set; }

        public Guid PdvSaleId { get; set; }
        public Guid? OrderId { get; set; }

        /// <summary><see cref="Enums.EnumPdvSaleStatus"/>.</summary>
        public int Status { get; set; }

        /// <summary>
        /// True when this call found the sale already recorded and returned it rather than creating
        /// it. The terminal treats both the same — it just drops the outbox row — but a till that
        /// reports nothing but duplicates has a bug worth seeing.
        /// </summary>
        public bool WasAlreadyRecorded { get; set; }

        /// <summary>
        /// Set when <see cref="Status"/> is Rejected. A sentence, because the operator reads it.
        /// A rejected sale is final: the terminal must stop retrying and raise it with a human.
        /// </summary>
        public string? RejectReason { get; set; }

        /// <summary>
        /// Set when the sale was refused before anything was recorded, so the terminal may correct it
        /// and send the same sale again. See <see cref="DiscountApprovalRequired"/>.
        /// </summary>
        public string? RejectCode { get; set; }

        public const string DiscountApprovalRequired = "DISCOUNT_APPROVAL_REQUIRED";
    }

    /// <summary>One line of a sale that needs review: what the catalog said and what was charged.</summary>
    public sealed class PdvReviewLineDTO
    {
        public Guid ProductId { get; set; }
        public decimal Quantity { get; set; }
        public decimal CatalogPrice { get; set; }
        public decimal ChargedPrice { get; set; }
        public bool IsWeighed { get; set; }
    }

    /// <summary>An offline sale discounted above the cashier limit without a verified approval.</summary>
    public sealed class PdvSaleReviewDTO
    {
        public Guid ClientSaleId { get; set; }
        public Guid? OrderId { get; set; }
        public string TerminalId { get; set; } = string.Empty;
        public Guid OperatorUserId { get; set; }
        public DateTime SoldAt { get; set; }
        public decimal DeclaredDiscount { get; set; }

        /// <summary>What the lines were charged below the catalog when the sale reached the server.</summary>
        public decimal CatalogDifference { get; set; }

        public IReadOnlyList<PdvReviewLineDTO> Lines { get; set; } = [];
    }

    /// <summary>The server's answer to a supervisor PIN typed at an online till.</summary>
    public sealed class ApproveOverrideResponseDTO
    {
        public Guid ApprovalId { get; set; }
        public bool Approved { get; set; }
    }

    public sealed class PdvSaleSyncBatchResultDTO
    {
        public IEnumerable<PdvSaleSyncResultDTO> Results { get; set; } = [];
    }

    /// <summary>
    /// One product as the till needs it: enough to scan, price, sell and later emit fiscally,
    /// and nothing else.
    /// </summary>
    public sealed class PdvCatalogItemDTO
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Cean { get; set; }
        public string? Sku { get; set; }
        public decimal DefaultValue { get; set; }
        public decimal StorageQuantity { get; set; }
        public string UnitOfMeasure { get; set; } = "Unit";
        public bool IsService { get; set; }
        public bool? IsActive { get; set; }

        /// <summary>Needed at the till only to build an NFC-e line offline.</summary>
        public string? Ncm { get; set; }
        public string? Cest { get; set; }
        public string? CfopIntra { get; set; }
        public byte? Origem { get; set; }
        public string? UnidadeTributavel { get; set; }

        /// <summary>
        /// Server clock when this row last changed, which is what the terminal sends back as its
        /// delta cursor. Not the terminal's clock: a till whose date is wrong would otherwise skip
        /// every price change made while it was drifting.
        /// </summary>
        public DateTime ChangedAt { get; set; }
    }

    /// <summary>
    /// A page of catalog changes plus the cursor to resume from.
    /// </summary>
    public sealed class PdvCatalogPageDTO
    {
        public IEnumerable<PdvCatalogItemDTO> Items { get; set; } = [];
        public DateTime ServerTimeUtc { get; set; }
        public DateTime? NextCursor { get; set; }
        public bool HasMore { get; set; }
    }

    /// <summary>
    /// One product's thumbnail, and the hash that lets a till skip it next time.
    /// </summary>
    public sealed class PdvProductImageDTO
    {
        public Guid ProductId { get; set; }
        public string? Hash { get; set; }
        public string ThumbnailBase64 { get; set; } = string.Empty;
        public DateTime ChangedAt { get; set; }
    }

    /// <summary>A page of thumbnails plus the cursor to resume from. Mirrors <see cref="PdvCatalogPageDTO"/>.</summary>
    public sealed class PdvProductImagePageDTO
    {
        public IEnumerable<PdvProductImageDTO> Items { get; set; } = [];
        public DateTime ServerTimeUtc { get; set; }
        public DateTime? NextCursor { get; set; }
        public bool HasMore { get; set; }
    }

    /// <summary>
    /// The credential for a newly enrolled till.
    /// </summary>
    public sealed class EnrollTerminalResponseDTO
    {
        public string TerminalId { get; set; } = string.Empty;
        public string Credential { get; set; } = string.Empty;
    }

    /// <summary>
    /// What a till gets back from a successful login.
    /// </summary>
    public sealed class PdvLoginResponseDTO
    {
        public string Token { get; set; } = string.Empty;
        public string RefreshToken { get; set; } = string.Empty;
        public Guid UserId { get; set; }
        public Guid EnterpriseId { get; set; }
        public IReadOnlyList<string> Permissions { get; set; } = [];
    }

    /// <summary>
    /// One supervisor a till may ask to authorise an override.
    /// </summary>
    public sealed class SupervisorVerifierDTO
    {
        public Guid UserId { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public IReadOnlyList<string> Permissions { get; set; } = [];
    }

    /// <summary>
    /// Everything a till needs to decide, on its own, who may do what.
    /// </summary>
    public sealed class PdvSyncStateDTO
    {
        public DateTime ServerTimeUtc { get; set; }
        public IReadOnlyList<PdvOperatorDTO> Operators { get; set; } = [];

        /// <summary>
        /// Refused overrides from across the estate, inside the server's recent window. The till
        /// counts these so a supervisor's lockout follows them from one terminal to the next.
        /// </summary>
        public IReadOnlyList<PdvFailedOverrideDTO> FailedOverrides { get; set; } = [];

        /// <summary>Users the till must purge. Absence from <c>Operators</c> is not enough: a till syncing a partial page would read it as "not mentioned" rather than "revoked".</summary>
        public IReadOnlyList<Guid> RevokedUserIds { get; set; } = [];

        /// <summary>
        /// Whether confirmed PIX is available at this shop's tills right now.
        /// </summary>
        public bool PixEnabled { get; set; }

        /// <summary>
        /// Whether a sale rung at this shop's tills gets an NFC-e.
        /// </summary>
        public bool NFCeEnabled { get; set; }

        /// <summary>Largest discount an operator may give without a supervisor, as a percentage of the sale.</summary>
        public decimal CashierDiscountLimitPercent { get; set; }

        /// <summary>
        /// Base64 SubjectPublicKeyInfo of the RSA key an offline approval is encrypted to
        /// (RSA-OAEP-SHA256). Null when offline approvals cannot be verified here.
        /// </summary>
        public string? ApprovalPublicKey { get; set; }
    }

    /// <summary>
    /// One operator a till knows about, and what they may do at it.
    /// </summary>
    public sealed class PdvOperatorDTO
    {
        public Guid UserId { get; set; }
        public Guid EnterpriseId { get; set; }

        /// <summary>What the operator types at the till. The terminal's offline cache keys on it.</summary>
        public string UserName { get; set; } = string.Empty;

        public string DisplayName { get; set; } = string.Empty;
        public IReadOnlyList<string> Permissions { get; set; } = [];

        /// <summary>Whether this person may be asked to approve at the till: supervisor tier, with a PIN set.</summary>
        public bool CanApprove { get; set; }
    }

    /// <summary>What the ERP recorded for an override, and whether it had already been told.</summary>
    public sealed class RegisterOverrideResponseDTO
    {
        public Guid ClientOverrideId { get; set; }

        /// <summary>True when this id was already on file — a till resending its backlog, not a second override.</summary>
        public bool WasAlreadyRecorded { get; set; }
    }

    /// <summary>
    /// A refused override, as the till is told about it.
    /// </summary>
    public sealed class PdvFailedOverrideDTO
    {
        public Guid SupervisorUserId { get; set; }
        public DateTime OccurredAt { get; set; }
    }

    /// <summary>
    /// A charge as the terminal is allowed to see it.
    /// </summary>
    public sealed class PdvChargeDTO
    {
        public Guid ChargeId { get; set; }

        /// <summary><see cref="Enums.EnumPdvChargeStatus"/>.</summary>
        public int Status { get; set; }

        /// <summary>The copia-e-cola string, rendered as a QR at the till.</summary>
        public string QrPayload { get; set; } = string.Empty;

        public decimal Amount { get; set; }
        public DateTime ExpiresAt { get; set; }

        /// <summary>The bank's end-to-end id, once it has one. Null until the money lands.</summary>
        public string? EndToEndId { get; set; }
    }
}
