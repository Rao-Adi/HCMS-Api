using Dapper;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using HCMS_Api.Common;
using HCMS_Api.Common.DMS;
using HCMS_Api.Common.Misc;
using HCMS_Api.Components.DMS.Common;
using HCMS_Api.Components.DMS.Common.Dapper;
using HCMS_Api.Components.DMS.Common.DataAccess;
using HCMS_Api.Components.DMS.Common.Models;
using HCMS_Api.Components.DMS.Common.Models.Enums;
using Microsoft.Extensions.DependencyInjection;
using OfficeOpenXml;
using System.Data;
using System.Globalization;
using System.Text.Json;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace HCMS_Api.Components.DMS.ESS;

public class DocumentComponent
{
    private readonly DMSUtilities _utilities;
    private readonly DMSDataServices _dataservice;
    private readonly IConfiguration _configuration;
    private readonly ClientContextService _clientContextService;
    private readonly IDMSDapperDataService _dapperService;
    private readonly ILogger<DocumentComponent> _logger;
    private readonly IHttpContextAccessor _http;
    private readonly DMSCommon _common;
    private readonly NotificationComponent _notificationComponent;
    private readonly PeoplePartnersComponent _peoplePartnersComponent;
    private readonly WorkflowStepComponent _workflowStepComponent;
    private readonly AuditLogComponent _auditLogComponent;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    public DocumentComponent(
        DMSUtilities utilities
        , DMSDataServices dataservice
        , IConfiguration configuration
        , ClientContextService clientContextService
        , IDMSDapperDataService dapper
        , ILogger<DocumentComponent> logger
        , IHttpContextAccessor http,
        DMSCommon common,
        NotificationComponent notificationComponent,
        PeoplePartnersComponent peoplePartnersComponent,
        WorkflowStepComponent workflowStepComponent,
        AuditLogComponent auditLogComponent,
        IServiceScopeFactory serviceScopeFactory
        )
    {
        _http = http;
        _logger = logger;
        _utilities = utilities;
        _dataservice = dataservice;
        _configuration = configuration;
        _clientContextService = clientContextService;
        _dapperService = dapper;
        _common = common;
        _notificationComponent = notificationComponent;
        _peoplePartnersComponent = peoplePartnersComponent;
        _workflowStepComponent = workflowStepComponent;
        _auditLogComponent = auditLogComponent;
        _serviceScopeFactory = serviceScopeFactory;
    }

    // Full current-state snapshot of a document for the audit log -- see
    // DocumentRequestComponent.BuildRequestSnapshotJson for why this is assembled at the app
    // level (after all of an action's writes complete) instead of via the generic DB trigger:
    // a document's meaningful state spans the Documents row plus its user/role distribution
    // tables, and a row-level trigger can't see writes that happen later in the same transaction.
    private async Task<string?> BuildDocumentSnapshotJson(int companyId, int documentId, IDbTransaction transaction)
    {
        var document = await _common.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT * FROM Documents WHERE Id = @documentId AND CompanyId = @companyId;",
            new { documentId, companyId }, transaction);
        var userDistributions = await _common.QueryAsync<dynamic>(
            "SELECT * FROM DocumentUserDistributions WHERE DocumentId = @documentId AND CompanyId = @companyId;",
            new { documentId, companyId }, transaction);
        var roleDistributions = await _common.QueryAsync<dynamic>(
            "SELECT * FROM DocumentRoleDistributions WHERE DocumentId = @documentId AND CompanyId = @companyId;",
            new { documentId, companyId }, transaction);

        if (document == null) return null;

        return JsonSerializer.Serialize(new
        {
            Document = ToDict(document),
            UserDistributions = userDistributions.Select(ToDict).ToList(),
            RoleDistributions = roleDistributions.Select(ToDict).ToList()
        });
    }

    private static Dictionary<string, object>? ToDict(object? row) =>
        row == null ? null : new Dictionary<string, object>((IDictionary<string, object>)row);
    static DocumentComponent()
    {
        // Required for EPPlus in non-Windows environments or when running in certain contexts.
        ExcelPackage.License.SetNonCommercialPersonal("DMS");
    }


    public async Task<DocumentReadDto> CreateAsync(DocumentCreateDto input)
    {

        // UC-32: Next Review Date is a mandatory field
        if (input.NextReviewDate == default || input.NextReviewDate.Year < 2000)
            throw new CustomException("A valid Next Review Date is mandatory.", 400);

        // UC-32: Document Number should be provided for Legacy Documents
        if (string.IsNullOrWhiteSpace(input.DocumentNumber))
            throw new CustomException("Document Number is required for legacy document upload.", 400);

        if (input.DocumentFile == null || input.DocumentFile.Length == 0)
            throw new CustomException("Document file is required.", 400);

        // 1️⃣ Extract userId
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        var clientIp = _clientContextService.GetClientIP();
        int CompanyId = int.Parse(_CompanyId);
        var empId = _utilities.GetEmpid(clientIp);
        var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());
        // A record must never be saved without knowing who made it. A blank code means the employee lookup
        // failed (the remote HCMS database was slow), not that nobody is logged in -- refuse, instead of
        // saving a blank CreatedBy that later shows as an empty "Requested By" and duplicates inbox rows.
        if (string.IsNullOrWhiteSpace(empCode))
            throw new CustomException("Your session could not be verified. Please try again.", 401);

        // 2️⃣ Prepare upload path
        var uploadsRoot = DmsPaths.WebRootCombine("uploads", "documents");
        if (!Directory.Exists(uploadsRoot))
            Directory.CreateDirectory(uploadsRoot);

        // 3️⃣ Create unique filename
        var fileExtension = Path.GetExtension(input.DocumentFile.FileName);
        var fileName = $"{input.DocumentFile.FileName}";
        var filePath = Path.Combine(uploadsRoot, fileName);

        // 4️⃣ Save file to disk
        using (var stream = new FileStream(filePath, FileMode.Create))
        {
            await input.DocumentFile.CopyToAsync(stream);
        }

        // 5️⃣ Generate URL
        var documentUrl = $"/uploads/documents/{fileName}";

        await using var tx = await _common.BeginTransactionAsync();
        try
        {
            // Check duplicate by DocumentNumber OR Title
            int exists = await _common.QueryFirstOrDefaultAsync<int>(@"
                SELECT COUNT(1)
                FROM Documents
                WHERE Title = @Title OR DocumentNumber = @DocumentNumber
                  AND IsDeleted = FALSE;",
                    new { Title = input.DocumentName, DocumentNumber = input.DocumentNumber }, tx);

            if (exists > 0)
                throw new CustomException("Document Title or Document Number already exists.", 409);


            var newId = await _common.ExecuteScalarAsync<int>(@"
                INSERT INTO Documents
                ( 
                    CompanyId, DocumentNumber, DocumentTypeCode, Title, NextReviewDate, DivisionCode, DepartmentCode,
                    SubDepartmentCode, BusinessDomainCode, DocumentURL, IsActive, IsDeleted, CreatedAt, CreatedBy, LastModifiedAt, LastModifiedBy
                )
                VALUES
                (
                    @CompanyId, @DocumentNumber, @DocumentTypeCode, @Title, @NextReviewDate, @DivisionCode, @DepartmentCode, 
                    @SubDepartmentCode, @BusinessDomainCode, @DocumentUrl, TRUE, FALSE, NOW(), @UserId, NOW(), @UserId
                )
                RETURNING Id
                ", new
            {
                CompanyId,
                DocumentNumber = input.DocumentNumber,
                DocumentTypeCode = input.DocumentTypeCode,
                Title = input.DocumentName,
                NextReviewDate = input.NextReviewDate,
                DivisionCode = input.DivisionCode,
                DepartmentCode = input.DepartmentCode,
                SubDepartmentCode = input.SubDepartmentCode,
                BusinessDomainCode = input.BusinessDomainCode,
                DocumentUrl = documentUrl,
                UserId = empCode
            }, tx);

            // UC-32: Active Archival - Insert initial effective version.
            // VersionType 2 = Effective (1 is a pending draft). A legacy document is already in force,
            // so it is issued as effective -- the same way the bulk import does it. Written as 1 it sat
            // as an unissued draft and showed up under Draft/Reverted Documents.
            await _common.ExecuteAsync(@"
            INSERT INTO DocumentVersions
            (
                CompanyId, DocumentId, Version, VersionType, IsActive, IsDeleted, CreatedAt, CreatedBy, LastModifiedAt, LastModifiedBy
            )
            VALUES
            (
                @CompanyId, @DocumentId, @Version, 2, TRUE, FALSE, NOW(), @UserId, NOW(), @UserId
            )
            ", new
            {
                CompanyId,
                DocumentId = newId,
                Version = NormalizeLegacyVersion(input.Version),
                UserId = empCode
            }, tx);

            //-----------------------------------------
            // 4️⃣ Insert Effective State
            //-----------------------------------------
            // A legacy upload skips the request/approval workflow: per policy it is Effective
            // immediately (same as BulkImportDocumentMetadataAsync). It was written as DRAFT, which
            // is why it appeared under Draft/Reverted Documents. The comment is the marker
            // GetAllAsync (the Uploaded Documents tab) uses to still recognise it as an import.
            await _common.ExecuteAsync(@"
            INSERT INTO DocumentStateHistory
            (
                CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy, Comments, ChangedAt
            )
            VALUES
            (
                @CompanyId, @DocumentId, NULL, (SELECT Id FROM DocumentStates WHERE Code = 'EFFECTIVE'),
                @UserId, 'Legacy upload -- Effective per policy', NOW()
            )
            ", new { CompanyId, DocumentId = newId, UserId = empCode }, tx);

            var createSnapshotJson = await BuildDocumentSnapshotJson(CompanyId, newId, tx);
            await _auditLogComponent.LogActionAsync(CompanyId, empCode, "Document Created", "Document",
                newId, _clientContextService.GetRequestIpAddress(), newValues: createSnapshotJson, transaction: tx);

            await tx.CommitAsync();

            // Fetch inserted record
            string selectQuery = $@"
            SELECT doc.* from vw_documents doc
            WHERE doc.Id = {newId}";

            DataTable dt = await _common.ExecuteSqlQuery(selectQuery);

            if (dt == null || dt.Rows.Count == 0)
                throw new Exception("Failed to fetch created document");

            DataRow row = dt.Rows[0];

            return new DocumentReadDto
            {
                Id = row.Field<int>("Id"),
                CompanyId = row.Field<int>("CompanyId"),
                Company = row.Field<string>("Company"),
                DocumentNumber = row.Field<string>("DocumentNumber"),
                DocumentTypeCode = row.Field<string>("DocumentTypeCode"),

                Division = row.Field<string>("Division"),
                DivisionCode = row.Field<string>("DivisionCode"),

                Department = row.Field<string>("Department"),
                DepartmentCode = row.Field<string>("DepartmentCode"),

                SubDepartment = row.Field<string>("SubDepartment"),
                SubDepartmentCode = row.Field<string>("SubDepartmentCode"),

                BusinessDomain = row.Field<string>("BusinessDomain"),
                BusinessDomainCode = row.Field<string>("BusinessDomainCode"),

                Title = row.Field<string>("Title"),
                Version = row.Table.Columns.Contains("Version") && !row.IsNull("Version") ? row.Field<string>("Version") : string.Empty,

                NextReviewDate = (row.Table.Columns.Contains("NextReviewDate") && !row.IsNull("NextReviewDate"))
                                ? row.Field<DateOnly>("NextReviewDate").ToString("yyyy-MM-dd") : string.Empty,

                DocumentURL = row.Field<string>("DocumentURL"),
                IsDeleted = row.Field<bool>("IsDeleted"),
                IsActive = row.Field<bool>("IsActive"),
                CreatedAt = row.Field<DateTime>("CreatedAt").ToString("yyyy-MM-dd HH:mm:ss"),
                CreatedBy = row.Field<string>("CreatedBy"),
                LastModifiedAt = row.Field<DateTime>("LastModifiedAt").ToString("yyyy-MM-dd HH:mm:ss"),
                LastModifiedBy = row.Field<string>("LastModifiedBy")
            };
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }


    public async Task<PaginationResult<DocumentReadDto>> GetAllAsync(TableFiltersDto input)
    {
        try
        {
            // Only documents imported through Upload Old Documents, which is what this list is.
            //
            // The old test was "RequestId IS NULL" -- did not come from a Document Request. That
            // is true of an imported record, but just as true of every document created directly
            // on the Create/Update Document screen, so the entire direct-creation path showed up
            // here alongside the imports.
            //
            // An imported record is inserted straight into Documents with its number and file
            // already decided and never enters the workflow. Anything authored in the system gets a
            // DRAFT row the moment it is created.
            //
            // Imports used to have no DocumentStateHistory at all; they are now written straight to
            // EFFECTIVE (legacy upload and bulk import both), with a marker comment on that one row.
            // So "imported" now means: no history other than that marker -- the moment a revision or
            // obsoletion adds a real transition, it is no longer listed here, as before.
            var whereClause = @"
                WHERE doc.IsDeleted = False
                  AND NOT EXISTS (
                      SELECT 1 FROM DocumentStateHistory dsh
                      WHERE dsh.DocumentId = doc.Id AND dsh.CompanyId = doc.CompanyId
                        AND NOT (dsh.FromStateId IS NULL
                                 AND (dsh.Comments LIKE 'Legacy upload%' OR dsh.Comments LIKE 'Bulk imported%'))
                  )
                  AND doc.IsActive = " + (input.IsActive ? "True" : "False");

            // Search
            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@"
                AND (
                    UPPER(doc.Title) LIKE '%{search}%'
                    OR UPPER(doc.DocumentNumber) LIKE '%{search}%' 
                    OR UPPER(doc.Division) LIKE '%{search}%'
                    OR UPPER(doc.Department) LIKE '%{search}%'
                    OR UPPER(doc.SubDepartment) LIKE '%{search}%'
                    OR UPPER(doc.DocumentType) LIKE '%{search}%' 
                )";
            }

            // Sorting (whitelisted to avoid SQL Injection)
            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "DocumentNumber" => "doc.DocumentNumber",
                "DocumentTypeCode" => "doc.DocumentTypeCode",
                "DepartmentCode" => "doc.DepartmentCode",
                "DivisionCode" => "doc.DivisionCode",
                "SubDepartmentCode" => "doc.SubDepartmentCode",
                "BusinessDomainCode" => "doc.BusinessDomainCode",
                "Title" => "doc.Title",
                "CREATEDAT" => "doc.CreatedAt",
                "CREATEDBY" => "doc.CreatedBy",
                "LASTMODIFIEDAT" => "doc.LastModifiedAt",
                "LASTMODIFIEDBY" => "doc.LastModifiedBy",
                "ISACTIVE" => "doc.IsActive",
                _ => "doc.DocumentNumber"
            };

            string sortDirection = input.SortBy?.ToUpper() == "DESC" ? "DESC" : "ASC";

            int offset = (input.PageNumber - 1) * input.PageSize;

            string query = $@"
                        SELECT doc.*
                        FROM VW_Documents doc 
                        {whereClause}
                        ORDER BY {sortColumn} {sortDirection}
                        OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;

                        SELECT COUNT(1)
                        FROM VW_Documents doc
                        {whereClause};
                    ";

            DataSet ds = await _common.ExecuteSqlQueryMultiple(query);
            DataTable divisionsTable = ds.Tables[0];  // your first result set (paged data)
            DataTable countTable = ds.Tables[1];      // second result set (count)
                                                      // ✅ SAFETY CHECKS
            if (divisionsTable == null || divisionsTable.Rows.Count == 0)
            {
                return new PaginationResult<DocumentReadDto>
                {
                    Items = new List<DocumentReadDto>(),
                    TotalCount = 0
                };
            }

            var divisions = divisionsTable.AsEnumerable()
                .Select(row => new DocumentReadDto
                {
                    Id = row.Table.Columns.Contains("Id") ? row.Field<int>("Id") : 0,

                    CompanyId = row.Field<int>("CompanyId"),
                    Company = row.Field<string>("Company"),

                    DocumentNumber = row.Table.Columns.Contains("DocumentNumber") ? row.Field<string>("DocumentNumber") : string.Empty,

                    DocumentType = row.Table.Columns.Contains("DocumentType") ? row.Field<string>("DocumentType") : string.Empty,
                    DocumentTypeCode = row.Table.Columns.Contains("DocumentTypeCode") ? row.Field<string>("DocumentTypeCode") : string.Empty,

                    Division = row.Table.Columns.Contains("Division") ? row.Field<string>("Division") : string.Empty,
                    DivisionCode = row.Table.Columns.Contains("DivisionCode") ? row.Field<string>("DivisionCode") : string.Empty,

                    Department = row.Table.Columns.Contains("Department") ? row.Field<string>("Department") : string.Empty,
                    DepartmentCode = row.Table.Columns.Contains("DepartmentCode") ? row.Field<string>("DepartmentCode") : string.Empty,

                    SubDepartment = row.Table.Columns.Contains("SubDepartment") ? row.Field<string>("SubDepartment") : string.Empty,
                    SubDepartmentCode = row.Table.Columns.Contains("SubDepartmentCode") ? row.Field<string>("SubDepartmentCode") : string.Empty,

                    BusinessDomain = row.Table.Columns.Contains("BusinessDomain") ? row.Field<string>("BusinessDomain") : string.Empty,
                    BusinessDomainCode = row.Table.Columns.Contains("BusinessDomainCode") ? row.Field<string>("BusinessDomainCode") : string.Empty,

                    Title = row.Table.Columns.Contains("Title") ? row.Field<string>("Title") : string.Empty,
                    Version = row.Table.Columns.Contains("Version") ? row.Field<string>("Version") : string.Empty,


                    NextReviewDate = (row.Table.Columns.Contains("NextReviewDate") && !row.IsNull("NextReviewDate"))
                                ? row.Field<DateOnly>("NextReviewDate").ToString("yyyy-MM-dd") : string.Empty,

                    DocumentURL = row.Table.Columns.Contains("DocumentURL") ? row.Field<string>("DocumentURL") : string.Empty,
                    IsActive = row.Table.Columns.Contains("IsActive") && row.Field<bool?>("IsActive") == true,
                    IsDeleted = row.Table.Columns.Contains("IsDeleted") && row.Field<bool?>("IsDeleted") == true,
                    CreatedAt = (row.Table.Columns.Contains("CreatedAt") && !row.IsNull("CreatedAt"))
                                ? row.Field<DateTime>("CreatedAt").ToString("yyyy-MM-dd HH:mm:ss") : string.Empty,
                    CreatedBy = row.Table.Columns.Contains("CreatedBy") ? row.Field<string>("CreatedBy") : string.Empty,
                    LastModifiedAt = (row.Table.Columns.Contains("LastModifiedAt") && !row.IsNull("LastModifiedAt"))
                                     ? row.Field<DateTime>("LastModifiedAt").ToString("yyyy-MM-dd HH:mm:ss") : string.Empty,
                    LastModifiedBy = row.Table.Columns.Contains("LastModifiedBy") ? row.Field<string>("LastModifiedBy") : string.Empty,
                })
                .ToList();

            int totalCount = 0;
            if (countTable != null && countTable.Rows.Count > 0)
            {
                totalCount = Convert.ToInt32(countTable.Rows[0][0]);
            }

            return new PaginationResult<DocumentReadDto>
            {
                Items = divisions,
                TotalCount = totalCount
            };
        }
        catch (Exception)
        {
            throw;
        }
    }


    public async Task<IQueryable<SelectListDto>> GetAllSelectList()
    {
        try
        {
            string query = @"
            SELECT Id, Name
            FROM Documents
            WHERE IsActive = True
              AND IsDeleted = False
            ORDER BY Name";

            DataTable dt = await _common.ExecuteSqlQuery(query);

            var list = dt.AsEnumerable()
                .Select(row => new SelectListDto
                {
                    Code = row.Field<string>("Id"),
                    Value = row.Field<string>("Name")
                })
                .ToList();

            return list.AsQueryable();
        }
        catch (Exception)
        {
            throw;
        }
    }


    public async Task<DocumentReadDto> GetByCodeAsync(string documentNumber)
    {
        try
        {
            string query = $@"SELECT doc.* from vw_documents doc
                WHERE doc.DocumentNumber = {documentNumber}
                  AND doc.IsActive = True
                  AND doc.IsDeleted = False";

            DataTable dt = await _common.ExecuteSqlQuery(query);

            if (dt.Rows.Count == 0)
                throw new CustomException("Documents not found", 404);

            DataRow row = dt.Rows[0];

            return new DocumentReadDto
            {
                Id = row.Field<int>("Id"),

                CompanyId = row.Field<int>("CompanyId"),
                Company = row.Field<string>("Company"),

                DocumentNumber = row.Field<string>("DocumentNumber"),
                DocumentTypeCode = row.Field<string>("DocumentTypeCode"),

                Division = row.Field<string>("Division"),
                DivisionCode = row.Field<string>("DivisionCode"),

                Department = row.Field<string>("Department"),
                DepartmentCode = row.Field<string>("DepartmentCode"),

                SubDepartment = row.Field<string>("SubDepartment"),
                SubDepartmentCode = row.Field<string>("SubDepartmentCode"),

                BusinessDomain = row.Field<string>("BusinessDomain"),
                BusinessDomainCode = row.Field<string>("BusinessDomainCode"),

                Title = row.Field<string>("Title"),

                NextReviewDate = row.Field<string>("NextReviewDate"),
                DocumentURL = row.Field<string>("DocumentURL"),
                IsDeleted = row.Field<bool>("IsDeleted"),
                IsActive = row.Field<bool>("IsActive"),
                CreatedAt = row.Field<DateTime>("CreatedAt").ToString("yyyy-MM-dd HH:mm:ss"),
                CreatedBy = row.Field<string>("CreatedBy"),
                LastModifiedAt = row.Field<DateTime>("LastModifiedAt").ToString("yyyy-MM-dd HH:mm:ss"),
                LastModifiedBy = row.Field<string>("LastModifiedBy")
            };
        }
        catch (Exception)
        {
            throw;
        }
    }

    // includeObsolete is opt-in: an obsoleted document is inactive (IsActive = FALSE, BL-012), so the
    // normal lookup reports it as "Documents not found". Only callers that must still reach a
    // retired document -- downloading it from My Documents -- pass true; everything else keeps
    // treating it as gone. Reads Vw_Documents_All in that case (see
    // db-changes-2026-10-06-my-documents-obsolete.sql).
    public async Task<DocumentReadDto> GetByIdAsync(int id, bool includeObsolete = false)
    {
        try
        {
            string query = includeObsolete
                ? $@"SELECT doc.* from vw_documents_all doc
                WHERE doc.Id = {id}
                  AND doc.IsDeleted = False"
                : $@"SELECT doc.* from vw_documents doc
                WHERE doc.Id = {id}
                  AND doc.IsActive = True
                  AND doc.IsDeleted = False";

            DataTable dt = await _common.ExecuteSqlQuery(query);

            if (dt.Rows.Count == 0)
                throw new CustomException("Documents not found", 404);

            DataRow row = dt.Rows[0];

            return new DocumentReadDto
            {
                Id = row.Field<int>("Id"),

                CompanyId = row.Field<int>("CompanyId"),
                Company = row.Field<string>("Company"),

                DocumentNumber = row.Field<string>("DocumentNumber"),
                DocumentTypeCode = row.Field<string>("DocumentTypeCode"),

                Division = row.Field<string>("Division"),
                DivisionCode = row.Field<string>("DivisionCode"),

                Department = row.Field<string>("Department"),
                DepartmentCode = row.Field<string>("DepartmentCode"),

                SubDepartment = row.Field<string>("SubDepartment"),
                SubDepartmentCode = row.Field<string>("SubDepartmentCode"),

                BusinessDomain = row.Field<string>("BusinessDomain"),
                BusinessDomainCode = row.Field<string>("BusinessDomainCode"),

                Title = row.Field<string>("Title"),

                NextReviewDate = row.Field<DateOnly?>("NextReviewDate")?.ToString("yyyy-MM-dd") ?? string.Empty,
                DocumentURL = row.Field<string>("DocumentURL"),
                IsDeleted = row.Field<bool>("IsDeleted"),
                IsActive = row.Field<bool>("IsActive"),
                CreatedAt = row.Field<DateTime>("CreatedAt").ToString("yyyy-MM-dd HH:mm:ss"),
                CreatedBy = row.Field<string>("CreatedBy"),
                LastModifiedAt = row.Field<DateTime>("LastModifiedAt").ToString("yyyy-MM-dd HH:mm:ss"),
                LastModifiedBy = row.Field<string>("LastModifiedBy")
            };
        }
        catch (Exception)
        {
            throw;
        }
    }


    public async Task<DocumentReadDto> GetByDivisionCodeAsync(string dCode)
    {
        try
        {
            string query = $@"SELECT doc.* from vw_documents doc
                WHERE doc.DivisionCode = '{dCode}'
                  AND doc.IsActive = True
                  AND doc.IsDeleted = False";

            DataTable dt = await _common.ExecuteSqlQuery(query);

            if (dt.Rows.Count == 0)
                throw new CustomException("Documents not found", 404);

            DataRow row = dt.Rows[0];

            return new DocumentReadDto
            {
                Id = row.Field<int>("Id"),

                CompanyId = row.Field<int>("CompanyId"),
                Company = row.Field<string>("Company"),

                DocumentNumber = row.Field<string>("DocumentNumber"),
                DocumentTypeCode = row.Field<string>("DocumentTypeCode"),

                Division = row.Field<string>("Division"),
                DivisionCode = row.Field<string>("DivisionCode"),

                Department = row.Field<string>("Department"),
                DepartmentCode = row.Field<string>("DepartmentCode"),

                SubDepartment = row.Field<string>("SubDepartment"),
                SubDepartmentCode = row.Field<string>("SubDepartmentCode"),

                BusinessDomain = row.Field<string>("BusinessDomain"),
                BusinessDomainCode = row.Field<string>("BusinessDomainCode"),

                Title = row.Field<string>("Title"),
                Version = row.Field<string>("Version"),

                NextReviewDate = row.Field<string>("NextReviewDate"),
                DocumentURL = row.Field<string>("DocumentURL"),
                IsDeleted = row.Field<bool>("IsDeleted"),
                IsActive = row.Field<bool>("IsActive"),
                CreatedAt = row.Field<DateTime>("CreatedAt").ToString("yyyy-MM-dd HH:mm:ss"),
                CreatedBy = row.Field<string>("CreatedBy"),
                LastModifiedAt = row.Field<DateTime>("LastModifiedAt").ToString("yyyy-MM-dd HH:mm:ss"),
                LastModifiedBy = row.Field<string>("LastModifiedBy")
            };
        }
        catch (Exception)
        {
            throw;
        }
    }


    public async Task<bool> SubmitDocumentAsync(SubmitDocument input)
    {
        await using var transaction = await _common.BeginTransactionAsync();

        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            //-------------------------------------------------
            // 0️⃣ "Create Document Directly" -- the caller skipped the Request/approval stage
            // entirely and never got a DocumentId from it, so one gets created right here,
            // inside this same transaction, before anything below (template attach, attributes,
            // training users, workflow kickoff) runs against it exactly as it would for a
            // request-driven document. When DocumentId is already a real id (today's flow),
            // this never runs and nothing below changes.
            //-------------------------------------------------

            // An Obsoletion does not create a document, and therefore does not get a document
            // number. BL-001 assigns a number only "upon final approval of the Request for
            // Creation/Revision"; BL-003 reserves the hyphenated suffix for Annexures
            // (DIV-DPT-SCT-TYP-###-A). Minting SOP-010-A for a retirement invented a number the
            // FSD never asks for AND collided with the annexure scheme, and it left two rows in
            // My Documents where BL-012 describes exactly one document being retired.
            //
            // The approval workflow instead runs against the document being retired. Nothing here
            // changes that document: it stays Effective, in force, until final approval retires it
            // (BL-012). The approver inbox is driven by workflow steps, not document state
            // (fn_get_my_inbox_documents), so it appears for approval without being disturbed.
            bool isObsoletionSubmission =
                string.Equals(input.ActivityTypeCode, "DRT-0003", StringComparison.OrdinalIgnoreCase);

            // A Revision is a new VERSION of an existing document, not a new document.
            //
            // BL-004/005/006 describe a revision purely as a version change (1.0 -> 1.1 for a
            // minor revision, 1.0 -> 2.0 for a major one). BL-001 issues a document number once,
            // and BL-003 reserves the "-A" suffix for Annexures. Creating a child document per
            // revision produced SOP-016-A for a revision of SOP-016 -- a number the FSD never
            // asks for, that collides with the annexure scheme, and that an audit reads as a
            // different document. It also split one document across two rows in every list.
            //
            // So the approval workflow runs against the document being revised. Its effective
            // version stays in force throughout -- a document under revision is still the
            // controlled copy -- and MakeDocumentEffectiveAsync archives it and promotes the new
            // draft version at final approval.
            bool isRevisionSubmission =
                string.Equals(input.ActivityTypeCode, "DRT-0002", StringComparison.OrdinalIgnoreCase);

            if (isObsoletionSubmission)
            {
                if (input.ParentDocumentId is not > 0)
                    throw new CustomException(
                        "Select the document to be obsoleted before submitting.", 400);

                input.DocumentId = input.ParentDocumentId.Value;

                // Client requirement: the user must go through the Distribution List and confirm
                // every entry's copy has actually been retrieved (digitally disabled, or the
                // physical copy collected) before an Obsoletion can go to the approver. A
                // document with no distribution rows at all has nothing to retrieve, so that
                // case is not blocked here.
                // Every entry needs a decision: a Physical copy marked retrieved, a Digital one disabled
                // (both flip the same IsRetrieved flag; Digital also withdraws the users' access).
                var unretrievedCount = await _common.ExecuteScalarAsync<int>(@"
                    SELECT COUNT(1) FROM DocumentRoleDistributions d
                    WHERE d.DocumentId = @DocumentId AND d.CompanyId = @CompanyId AND d.IsRetrieved = FALSE;",
                    new { input.DocumentId, CompanyId }, transaction);

                if (unretrievedCount > 0)
                    throw new CustomException(
                        "Confirm every Distribution List entry has been dealt with (physical copies marked retrieved, digital copies disabled) before submitting this Obsoletion.", 400);
            }
            else if (isRevisionSubmission)
            {
                if (input.ParentDocumentId is not > 0)
                    throw new CustomException(
                        "Select the document to be revised before submitting.", 400);

                input.DocumentId = input.ParentDocumentId.Value;

                // Idempotent: a revision sent back for rework already has its draft row and
                // continues on it, so resubmitting does not open a second version.
                await OpenRevisionDraftVersionAsync(CompanyId, input.DocumentId, empCode, transaction);

                // The Revision screen shows the document's Document Users and Distribution List and lets the person
                // change them. What is on screen at submission is what the approver must see -- but the document's own
                // list belongs to the version still in force, so it is NOT replaced here: the submitted list is kept as
                // the revision's proposed list and only becomes the document's when the revision is approved. Only when
                // the screen says it is showing those grids (ReplaceDistributions), never because a caller happened to
                // send empty lists. Obsoletion is not here: its list is shown for confirmation only and is never changed.
                if (input.ReplaceDistributions)
                {
                    DistributionListRules.Require(input.DistributionList);
                    await StageRevisionDistributionsAsync(CompanyId, input.DocumentId, input.DistributionList, input.UserIds, empCode, transaction);
                }
            }
            else if (input.DocumentId <= 0)
            {
                input.DocumentId = await CreateBareDocumentForSubmissionAsync(input, CompanyId, empCode, transaction);

                // Document Users / Distribution List -- the direct-create equivalent of what
                // CreateDocumentFromApprovedRequestAsync's own "Promote Role/User Distribution"
                // steps do when a Request-driven document is approved. There's no Request here
                // to promote from, so this inserts straight into DocumentRoleDistributions/
                // DocumentUserDistributions instead of the DocumentRequest* tables.
                DistributionListRules.Require(input.DistributionList);
                await InsertDocumentDistributionsAsync(CompanyId, input.DocumentId, input.DistributionList, input.UserIds, empCode, transaction);
            }
            else if (!string.IsNullOrWhiteSpace(input.DocumentName))
            {
                // Submitting a document that already exists AND carries the direct-create field
                // set -- i.e. resuming one saved via SaveDocumentAsDraftAsync, or one sent back
                // for rework, where the user may have edited any of it before hitting Submit.
                // Without this, every edit made after the draft was saved was silently dropped:
                // the branch above only ever runs for brand-new documents, and nothing else in
                // this method writes these columns.
                //
                // DocumentName is the discriminator because the legacy "Use an Approved Request"
                // path sends only documentid (its fields were captured on the Request and
                // promoted onto the Document at approval time), so it never enters here.
                await _common.ExecuteAsync(@"
                    UPDATE Documents
                    SET Title = COALESCE(@Title, Title),
                        Justification = COALESCE(@Justification, Justification),
                        DivisionCode = COALESCE(@DivisionCode, DivisionCode),
                        DepartmentCode = COALESCE(@DepartmentCode, DepartmentCode),
                        SubDepartmentCode = COALESCE(@SubDepartmentCode, SubDepartmentCode),
                        BusinessDomainCode = COALESCE(@BusinessDomainCode, BusinessDomainCode),
                        LastModifiedAt = NOW(), LastModifiedBy = @UserId
                    WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
                    new
                    {
                        Title = input.DocumentName,
                        input.Justification,
                        DivisionCode = NullIfBlank(input.DivisionCode),
                        DepartmentCode = NullIfBlank(input.DepartmentCode),
                        SubDepartmentCode = NullIfBlank(input.SubDepartmentCode),
                        BusinessDomainCode = NullIfBlank(input.BusinessDomainCode),
                        UserId = empCode,
                        input.DocumentId,
                        CompanyId
                    }, transaction);

                DistributionListRules.Require(input.DistributionList);

                // Delete-then-reinsert because InsertDocumentDistributionsAsync is pure-insert
                // (it would otherwise duplicate every row already saved with the draft).
                await _common.ExecuteAsync(@"
                    DELETE FROM DocumentRoleDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;
                    DELETE FROM DocumentUserDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;",
                    new { input.DocumentId, CompanyId }, transaction);
                await InsertDocumentDistributionsAsync(CompanyId, input.DocumentId, input.DistributionList, input.UserIds, empCode, transaction);
            }
            else if (input.ReplaceDistributions)
            {
                // "Use an Approved Request". The Document already exists and its title, cabinet
                // and justification came from the Request, so none of the branches above apply --
                // but Document Users and the Distribution List are editable on that screen (they
                // are prefilled there from what approving the Request promoted), and an edit the
                // person makes there has to land.
                //
                // Only a screen showing those grids sets ReplaceDistributions, so only it can
                // clear them. The presence of the fields is not enough on its own: callers that
                // do not show the grids send empty lists meaning "nothing to say", and acting on
                // that deleted what the Request had promoted.
                DistributionListRules.Require(input.DistributionList);
                await _common.ExecuteAsync(@"
                    DELETE FROM DocumentRoleDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;
                    DELETE FROM DocumentUserDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;",
                    new { input.DocumentId, CompanyId }, transaction);
                await InsertDocumentDistributionsAsync(CompanyId, input.DocumentId, input.DistributionList, input.UserIds, empCode, transaction);
            }

            //-------------------------------------------------
            // 1️⃣ Lock Document
            //-------------------------------------------------

            var doc = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT *
                FROM Documents
                WHERE Id = @DocumentId
                AND CompanyId = @CompanyId
                FOR UPDATE;",
            new { input.DocumentId, CompanyId }, transaction);

            if (doc == null)
                throw new CustomException("Document not found.", 404);

            //-------------------------------------------------
            // Attach/Update Template. If the caller provides a new file or content at
            // Document Creation time, it overwrites whatever the Document Request stage
            // set (or fills a gap if the Request stage set nothing). If nothing new is
            // provided here, whatever was already attached at Request time is kept as-is.
            //-------------------------------------------------

            // Skipped entirely for an Obsoletion: these now write to the document being RETIRED,
            // and retiring a document must never alter its content, attributes or training
            // assignments. FSD 4.1.3 makes the same point from the UI side -- the content viewer is
            // read-only and the Users section is disabled, "as no new users are assigned".
            if (!isObsoletionSubmission)
            {
                await AttachOrUpdateTemplateAsync(input, doc, CompanyId, empCode, transaction);

                //-------------------------------------------------
                // Validate & Save Attributes (NEW METHOD)
                //-------------------------------------------------

                await ValidateAndSaveAttributesAsync(input, doc, transaction);

                //-------------------------------------------------
                // Validate & Save Training Users
                //-------------------------------------------------
                await ValidateAndSaveTrainingUsersAsync(input.TrainingUsers, input.DocumentId, doc, CompanyId, empCode, transaction);
            }

            //-------------------------------------------------
            // 2️⃣ Resolve Correct Workflow Policy
            //-------------------------------------------------

            string Normalize(string? v) => string.IsNullOrWhiteSpace(v) || v == "0" || v.ToLower() == "null" ? "" : v.Trim();

            // A Revision or Obsoletion must run under the policy configured on the Approval
            // Workflow Policy screen's "Document Revision/Obsoletion" tab, which that screen saves
            // with EntityType = 'Revision' (see approval-workflow-policy-management.ts).
            //
            // This lookup used to be hardcoded to 'Document', so a revision quietly ran the
            // Document Creation policy instead: the approver configured for revisions never
            // received it, and the Workflow Authorities preview on the submit screen -- which does
            // look up 'Revision' (loadWorkflowAuthorities) -- showed one name while a different
            // one was actually assigned.
            //
            // Falls back to the Document policy when no Revision policy exists for the cabinet
            // scope, which is exactly how every revision behaved until now. Several scopes in this
            // data have a Document policy and no Revision one; failing those outright would be a
            // new outage rather than a fix.
            var isRevisionOrObsoletion = input.ActivityTypeCode is "DRT-0002" or "DRT-0003";

            var policyId = await ResolveWorkflowPolicyIdAsync(
                isRevisionOrObsoletion ? "Revision" : "Document");

            if (policyId == null && isRevisionOrObsoletion)
            {
                policyId = await ResolveWorkflowPolicyIdAsync("Document");

                if (policyId != null)
                {
                    // Pinned to a string first: doc is dynamic, and LogInformation is an extension
                    // method, which cannot be dispatched when any argument is dynamic.
                    string documentTypeForLog = Convert.ToString(doc.documenttypecode) ?? "";
                    _logger.LogInformation(
                        "No Revision workflow policy for document type {DocType} in that cabinet scope; "
                        + "falling back to the Document policy.", documentTypeForLog);
                }
            }

            async Task<int?> ResolveWorkflowPolicyIdAsync(string entityType) =>
                await _common.ExecuteScalarAsync<int?>(@"
                SELECT Id
                FROM WorkflowPolicies
                WHERE CompanyId = @CompanyId
                AND EntityType = @EntityType
                AND DocumentTypeCode = @DocType
                -- A level either matches the document exactly, or is left unscoped on the
                -- policy, which reads as 'applies to everything under this'. That is what lets
                -- one policy written for a Division cover its Departments, instead of needing a
                -- policy per leaf of the cabinet.
                AND COALESCE(DivisionCode, '')       IN ('', COALESCE(@DivisionCode, ''))
                AND COALESCE(DepartmentCode, '')     IN ('', COALESCE(@DepartmentCode, ''))
                AND COALESCE(SubDepartmentCode, '')  IN ('', COALESCE(@SubDepartmentCode, ''))
                AND COALESCE(BusinessDomainCode, '') IN ('', COALESCE(@BusinessDomainCode, ''))
                AND IsActive = TRUE
                AND IsDeleted = FALSE
                ORDER BY (CASE WHEN COALESCE(BusinessDomainCode, '') <> '' THEN 1 ELSE 0 END
                        + CASE WHEN COALESCE(SubDepartmentCode, '')  <> '' THEN 1 ELSE 0 END
                        + CASE WHEN COALESCE(DepartmentCode, '')     <> '' THEN 1 ELSE 0 END
                        + CASE WHEN COALESCE(DivisionCode, '')       <> '' THEN 1 ELSE 0 END) DESC,
                        Id DESC
                LIMIT 1;",
            new
            {
                CompanyId,
                EntityType = entityType,
                DocType = doc.documenttypecode,
                DivisionCode = Normalize(Convert.ToString(doc.divisioncode)),
                DepartmentCode = Normalize(Convert.ToString(doc.departmentcode)),
                SubDepartmentCode = Normalize(Convert.ToString(doc.subdepartmentcode)),
                BusinessDomainCode = Normalize(Convert.ToString(doc.businessdomaincode))
            }, transaction);

            if (policyId == null)
                throw new CustomException(
                    await DescribeWorkflowGapAsync(CompanyId, doc, null, transaction), 404);

            //-------------------------------------------------
            // 3️⃣ Resolve Active Policy Version
            //-------------------------------------------------

            var versionId = await _common.ExecuteScalarAsync<long?>(@"
                SELECT Id
                FROM WorkflowPolicyVersions
                WHERE CompanyId = @CompanyId
                AND WorkflowPolicyId = @PolicyId
                AND IsActive = TRUE
                LIMIT 1;",
            new
            {
                CompanyId,
                PolicyId = policyId
            }, transaction);

            if (versionId == null)
                throw new CustomException(
                    await DescribeWorkflowGapAsync(CompanyId, doc, null, transaction), 404);

            // A policy with no approvers is not a workflow. Without this the step loop below
            // simply had nothing to iterate: the document moved to Pending Approval with zero
            // approval steps and waited on nobody, which reads as success and never completes.
            var approverCount = await _common.ExecuteScalarAsync<int>(@"
                SELECT COUNT(1) FROM WorkflowStepDefinitions
                WHERE CompanyId = @CompanyId
                  AND WorkflowPolicyVersionId = @VersionId
                  AND IsActive = TRUE AND IsDeleted = FALSE;",
                new { CompanyId, VersionId = versionId }, transaction);

            if (approverCount == 0)
                throw new CustomException(
                    await DescribeWorkflowGapAsync(CompanyId, doc, policyId, transaction), 400);

            //-------------------------------------------------
            // 4️⃣ Promote Version (Rework Case)
            //-------------------------------------------------

            // Never for an Obsoletion: it runs against the document as it stands (no draft version is
            // opened and none is produced), so there is nothing to promote. A document that had been
            // sent back at some point made this throw "No valid document content found to promote."
            // and the obsoletion could not be submitted.
            if (!isObsoletionSubmission)
                await PromoteVersionAfterReworkAsync(CompanyId, input.DocumentId, empCode, transaction);

            //-------------------------------------------------
            // 5️⃣ Create Workflow Execution
            //-------------------------------------------------

            var executionId = await _common.ExecuteScalarAsync<long>(@"
                INSERT INTO WorkflowExecutions
                (
                    CompanyId, WorkflowPolicyVersionId, EntityType, EntityId, Status, StartedBy, ActivityTypeCode
                )
                VALUES
                (
                    @CompanyId, @VersionId, 'Document', @DocumentId, 'Running', @empCode, @ActivityTypeCode
                )
                RETURNING Id;",
            new
            {
                CompanyId,
                VersionId = versionId,
                input.DocumentId,
                empCode,
                // An Obsoletion now runs against the document being retired, whose own
                // ActivityTypeCode says how THAT document was created. What this execution is
                // doing therefore has to be recorded here.
                input.ActivityTypeCode
            }, transaction);

            //-------------------------------------------------
            // 6️⃣ Snapshot Workflow Steps
            //-------------------------------------------------

            var stepDefs = await _common.QueryAsync<dynamic>(@"
                SELECT Id, UserId, RoleId, DesignationId, StepOrder, CanAddAdHocApprover, HeadScope
                FROM WorkflowStepDefinitions
                WHERE WorkflowPolicyVersionId = @VersionId
                  -- Only live steps (see the same filter on the request side): what the form previewed is what runs.
                  AND IsActive = TRUE AND IsDeleted = FALSE
                ORDER BY StepOrder;", new { VersionId = versionId }, transaction);

            int runningStepOrder = 1;
            int inserted = 0;

            foreach (var stepDef in stepDefs)
            {
                if (stepDef.userid != null)
                {
                    string actualUserId = stepDef.userid;
                    var transferTo = await _common.ExecuteScalarAsync<string>(@"
                        SELECT EmployeeTo FROM ResponsibilityTransfers 
                        WHERE EmployeeFrom = @EmpFrom 
                        AND CompanyId = @CompanyId AND Status = 2 
                        AND EffectiveDateFrom <= CURRENT_DATE 
                        AND (EffectiveDateTo IS NULL OR EffectiveDateTo >= CURRENT_DATE) 
                        ORDER BY Id DESC LIMIT 1;",
                        new { EmpFrom = actualUserId, CompanyId }, transaction);

                    if (!string.IsNullOrEmpty(transferTo)) actualUserId = transferTo;


                    // Separated (HCMS status 0): cannot approve any more -- skip this step, the document goes to the next approver.

                    if (await EmployeeStatusHelper.IsSeparatedAsync(_common, CompanyId, actualUserId, transaction)) continue;

                    await _common.ExecuteAsync(@"
                        INSERT INTO WorkflowExecutionSteps (CompanyId, WorkflowExecutionId, StepDefinitionId, AssignedUserId, AssignedRoleId, AssignedDesignationId, StepOrder, Observation, IsActive, CanAddAdHocApprover)
                        VALUES (@CompanyId, @ExecutionId, @StepDefId, @UserId, NULL, NULL, @StepOrder, '', FALSE, @CanAddAdHoc);",
                        new { CompanyId, ExecutionId = executionId, StepDefId = stepDef.id, UserId = actualUserId, StepOrder = runningStepOrder, CanAddAdHoc = (stepDef.canaddadhocapprover == true) }, transaction);
                    runningStepOrder++;
                    inserted++;
                }
                // "Head of Division / Department / Sub-Department" step: names no person, so the head of that unit of the document's
                // cabinet is worked out now (see WorkflowHeadResolver) and added as ordinary approver steps.
                else if (stepDef.headscope != null)
                {
                    int addedHeadSteps = await InsertHeadApproverStepsAsync(CompanyId, executionId, (int)stepDef.id, (string)stepDef.headscope, input.DocumentId, runningStepOrder, (stepDef.canaddadhocapprover == true), transaction);
                    runningStepOrder += addedHeadSteps;
                    inserted += addedHeadSteps;
                }
                else if (stepDef.roleid != null || stepDef.designationid != null)
                {
                    var employees = await _common.QueryAsync<string>(@"
                        SELECT TRIM(e.empcode)
                        FROM public.tblempjobprofile ejp
                        INNER JOIN public.tblEmployee e ON e.empid = ejp.empid
                        WHERE e.CompanyId = @CompanyId 
                          AND COALESCE(e.Active, 1) IN (1, 2) 
                          AND COALESCE(ejp.Active, TRUE) = TRUE
                          AND ((@RoleId::int IS NOT NULL AND ejp.roleid = @RoleId::int) OR (@DesignationId::int IS NOT NULL AND ejp.dsgid = @DesignationId::int))
                        ORDER BY e.empid ASC;",
                        new { CompanyId, RoleId = (int?)stepDef.roleid, DesignationId = (int?)stepDef.designationid }, transaction);

                    if (!employees.Any())
                        throw new CustomException("Workflow misconfigured — no active employees found for a configured Role/Designation step.", 404);

                    foreach (var emp in employees)
                    {
                        string actualUserId = emp;
                        var transferTo = await _common.ExecuteScalarAsync<string>(@"
                            SELECT EmployeeTo FROM ResponsibilityTransfers 
                            WHERE EmployeeFrom = @EmpFrom 
                            AND CompanyId = @CompanyId AND Status = 2 
                            AND EffectiveDateFrom <= CURRENT_DATE 
                            AND (EffectiveDateTo IS NULL OR EffectiveDateTo >= CURRENT_DATE) 
                            ORDER BY Id DESC LIMIT 1;",
                            new { EmpFrom = actualUserId, CompanyId }, transaction);

                        if (!string.IsNullOrEmpty(transferTo)) actualUserId = transferTo;

                        await _common.ExecuteAsync(@"
                            INSERT INTO WorkflowExecutionSteps (CompanyId, WorkflowExecutionId, StepDefinitionId, AssignedUserId, AssignedRoleId, AssignedDesignationId, StepOrder, Observation, IsActive, CanAddAdHocApprover)
                            VALUES (@CompanyId, @ExecutionId, @StepDefId, @UserId, NULL, NULL, @StepOrder, '', FALSE, @CanAddAdHoc);",
                            new { CompanyId, ExecutionId = executionId, StepDefId = stepDef.id, UserId = actualUserId, StepOrder = runningStepOrder, CanAddAdHoc = (stepDef.canaddadhocapprover == true) }, transaction);
                        runningStepOrder++;
                        inserted++;
                    }
                }
            }

            if (inserted < 1)
                throw new CustomException("Workflow misconfigured — no steps copied.", 404);

            // A document that was sent back for rework keeps the ad-hoc approver(s) an approver had added to it: they go back into
            // this new run, in the same place in the sequence.
            await CarryOverAdHocApproversAsync(CompanyId, empCode, input.DocumentId, executionId, transaction);

            //-------------------------------------------------
            // Ad-hoc approvers are NOT chosen here any more.
            //
            // They used to be picked by whoever submitted the document and appended after the last
            // step. The client moved that decision to the APPROVER: a step in the workflow policy can
            // carry "Can add ad-hoc approver", and the person on that step adds one (or more) while
            // approving, choosing where they sit in the remaining sequence -- see ApproveDocumentAsync
            // / AddAdHocApproversAsync. Anything an older client still sends in AdHocApprovers is
            // ignored on purpose, so a stale screen cannot put an unauthorised approver on a document.
            //-------------------------------------------------

            //-------------------------------------------------
            // 7️⃣ Activate First Step
            //-------------------------------------------------

            await _common.ExecuteAsync(@"
                UPDATE WorkflowExecutionSteps
                SET IsActive = TRUE
                WHERE WorkflowExecutionId = @ExecutionId
                AND StepOrder =
                (
                    SELECT MIN(StepOrder)
                    FROM WorkflowExecutionSteps
                    WHERE WorkflowExecutionId = @ExecutionId
                );",
            new { ExecutionId = executionId }, transaction);

            //-------------------------------------------------
            // 8️⃣ Insert State Change
            //-------------------------------------------------

            // Not written for an Obsoletion. The document being retired stays exactly as it is --
            // Effective and in force -- until final approval retires it (BL-012: "Upon FINAL
            // APPROVAL of the Obsoletion Request, the document status is changed to Inactive").
            // Moving it to Pending Approval here would drop a live document out of every
            // effective-document report for the duration of the obsoletion review.
            //
            // Not written for a Revision either, and for the same reason: the revision now runs
            // against the document itself, and that document is still the controlled, effective
            // copy while its next version is being reviewed. Marking it Pending Approval would
            // withdraw a live SOP from every effective-document report until the revision
            // finished -- and if the revision were then rejected, the document would have been
            // out of force for no reason at all.
            if (!isObsoletionSubmission && !isRevisionSubmission)
            {
                await _common.ExecuteAsync(@"
                INSERT INTO DocumentStateHistory
                (
                    CompanyId, DocumentId, FromStateId, ToStateId, WorkflowExecutionId, ChangedBy
                )
                VALUES
                (
                    @CompanyId, @DocumentId, 1, (SELECT Id FROM DocumentStates WHERE Code = 'PENDING_APPROVAL'), @ExecutionId, @empCode
                );",
            new
            {
                CompanyId,
                input.DocumentId,
                ExecutionId = executionId,
                empCode
            }, transaction);
            }

            // Prepare notification data
            var firstStepInfo = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT wes.StepOrder, d.Title, dv.Version
                FROM WorkflowExecutionSteps wes
                JOIN WorkflowExecutions we ON we.Id = wes.WorkflowExecutionId
                JOIN Documents d ON d.Id = we.EntityId
                LEFT JOIN DocumentVersions dv ON dv.DocumentId = d.Id AND dv.IsActive = TRUE
                WHERE wes.WorkflowExecutionId = @ExecutionId AND wes.IsActive = TRUE
                ORDER BY dv.CreatedAt DESC LIMIT 1;", new { ExecutionId = executionId }, transaction);

            List<string> approvers = new List<string>();
            string docTitle = "Unknown";
            string docVersion = "1.0";

            if (firstStepInfo != null)
            {
                docTitle = Convert.ToString(firstStepInfo.title) ?? "Unknown";
                docVersion = Convert.ToString(firstStepInfo.version) ?? "1.0";
                approvers = await _workflowStepComponent.GetNextStepApproversAsync(CompanyId, executionId, (int)firstStepInfo.steporder, transaction);
            }

            if (approvers.Any())
            {
                var placeholders = new Dictionary<string, string> { { "Doc Name", docTitle }, { "V#", docVersion } };
                foreach (var approver in approvers)
                {
                    await _notificationComponent.TriggerNotificationAsync(NotificationScenario.PendingDocumentApproval, CompanyId, input.DocumentId, approver, placeholders, transaction);
                }
            }

            await transaction.CommitAsync();

            return true;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    // "Save as Draft" for a directly-created Document (mirrors DocumentRequestComponent's
    // CreateDraftDocumentRequestAsync/UpdateDraftDocumentRequestAsync pair, adapted to Documents).
    // Unlike SubmitDocumentAsync, this never touches WorkflowPolicies/WorkflowExecutions/
    // DocumentStateHistory -- the document is left exactly where it already is (freshly created
    // and still Draft, or a Reverted document re-saved and still Reverted, since its DRAFT-
    // transition row's WorkflowExecutionId is untouched either way). Content/Attributes/Training
    // are saved via the SAME methods SubmitDocumentAsync uses, just with enforceRequired: false
    // so an incomplete document can still be saved.
    public async Task<int> SaveDocumentAsDraftAsync(SubmitDocument input)
    {
        await using var transaction = await _common.BeginTransactionAsync();

        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());
            // A record must never be saved without knowing who made it. A blank code means the employee lookup
            // failed (the remote HCMS database was slow), not that nobody is logged in -- refuse, instead of
            // saving a blank CreatedBy that later shows as an empty "Requested By" and duplicates inbox rows.
            if (string.IsNullOrWhiteSpace(empCode))
                throw new CustomException("Your session could not be verified. Please try again.", 401);

            if (input.DocumentId <= 0)
            {
                // First-ever save -- CreateBareDocumentForSubmissionAsync already does exactly
                // what a first Draft needs: Documents + DocumentVersions "1.0" + DocumentStateHistory
                // (ToStateId=1, WorkflowExecutionId=NULL). Its own required-field checks
                // (DocumentTypeCode/DocumentName/Justification) are the same minimum bar the
                // frontend's own "Save as Draft" validation already enforces before this is called.
                input.DocumentId = await CreateBareDocumentForSubmissionAsync(input, CompanyId, empCode, transaction);
            }
            else
            {
                // Resuming an existing Draft or Reverted document.
                var existing = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                    SELECT * FROM Documents WHERE Id = @DocumentId AND CompanyId = @CompanyId FOR UPDATE;",
                    new { input.DocumentId, CompanyId }, transaction);
                if (existing == null)
                    throw new CustomException("Document not found.", 404);

                var currentStateId = await _common.ExecuteScalarAsync<int?>(@"
                    SELECT ds.Id
                    FROM DocumentStateHistory dsh
                    JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                    WHERE dsh.DocumentId = @DocumentId
                    ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1;",
                    new { input.DocumentId }, transaction);
                if (currentStateId != 1)
                    throw new CustomException("Only a Draft or Reverted document can be saved as a draft.", 409);

                await _common.ExecuteAsync(@"
                    UPDATE Documents
                    SET Title = COALESCE(@Title, Title),
                        Justification = COALESCE(@Justification, Justification),
                        DivisionCode = COALESCE(@DivisionCode, DivisionCode),
                        DepartmentCode = COALESCE(@DepartmentCode, DepartmentCode),
                        SubDepartmentCode = COALESCE(@SubDepartmentCode, SubDepartmentCode),
                        BusinessDomainCode = COALESCE(@BusinessDomainCode, BusinessDomainCode),
                        LastModifiedAt = NOW(), LastModifiedBy = @UserId
                    WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
                    new
                    {
                        Title = input.DocumentName,
                        input.Justification,
                        DivisionCode = NullIfBlank(input.DivisionCode),
                        DepartmentCode = NullIfBlank(input.DepartmentCode),
                        SubDepartmentCode = NullIfBlank(input.SubDepartmentCode),
                        BusinessDomainCode = NullIfBlank(input.BusinessDomainCode),
                        UserId = empCode,
                        input.DocumentId,
                        CompanyId
                    }, transaction);
            }

            // Refresh Distribution List / Document Users -- delete then reinsert, same "start
            // clean" approach the Request-side Draft update uses. Safe to run unconditionally
            // (including for a fresh document, where these tables are already empty) since
            // InsertDocumentDistributionsAsync is a pure-insert helper with no delete step of its
            // own.
            await _common.ExecuteAsync(@"
                DELETE FROM DocumentRoleDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;
                DELETE FROM DocumentUserDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;",
                new { input.DocumentId, CompanyId }, transaction);
            await InsertDocumentDistributionsAsync(CompanyId, input.DocumentId, input.DistributionList, input.UserIds, empCode, transaction);

            // Re-fetch the current row (CreateBareDocumentForSubmissionAsync/the UPDATE above may
            // have just changed it) for the three helpers below, which all read fields off this
            // dynamic row.
            var doc = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT * FROM Documents WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
                new { input.DocumentId, CompanyId }, transaction);

            await AttachOrUpdateTemplateAsync(input, doc, CompanyId, empCode, transaction, enforceRequired: false);
            await ValidateAndSaveAttributesAsync(input, doc, transaction, enforceRequired: false);
            await ValidateAndSaveTrainingUsersAsync(input.TrainingUsers, input.DocumentId, doc, CompanyId, empCode, transaction, enforceRequired: false);

            var snapshotJson = await BuildDocumentSnapshotJson(CompanyId, input.DocumentId, transaction);
            await _auditLogComponent.LogActionAsync(CompanyId, empCode, "Document Draft Saved", "Document",
                input.DocumentId, _clientContextService.GetRequestIpAddress(), newValues: snapshotJson, transaction: transaction);

            await transaction.CommitAsync();
            return input.DocumentId;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    // Uploaded file names sometimes arrive with the extension duplicated (e.g. a browser-downloaded
    // template gets re-saved by the OS/browser as "Template.docx.docx" before being re-uploaded here).
    // Collapses exactly one trailing repeat back to the original name.
    private static string SanitizeDuplicatedExtension(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return fileName;

        var ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) &&
            fileName.Length > ext.Length * 2 &&
            fileName.EndsWith(ext + ext, StringComparison.OrdinalIgnoreCase))
        {
            fileName = fileName.Substring(0, fileName.Length - ext.Length);
        }

        return fileName;
    }

    // "Create Document Directly" path -- called from SubmitDocumentAsync only when the caller
    // doesn't supply an existing DocumentId (input.DocumentId <= 0), i.e. the user skipped the
    // Request/approval stage entirely. Mirrors DocumentRequestComponent's
    // CreateDocumentFromApprovedRequestAsync Documents/DocumentVersions/DocumentStateHistory
    // insert shape, minus the Request/ParentDocumentId/distribution-promotion parts that don't
    // apply (there is no Request at all for this path -- RequestId and ParentDocumentId are left
    // NULL, same convention DocumentCreateDto's legacy-upload path already uses). Runs inside
    // SubmitDocumentAsync's own transaction, so any failure anywhere still rolls back everything
    // -- nothing is left half-created if e.g. the workflow-policy resolution fails afterward.
    private async Task<int> CreateBareDocumentForSubmissionAsync(SubmitDocument input, int companyId, string empCode, IDbTransaction transaction)
    {
        if (string.IsNullOrWhiteSpace(input.DocumentTypeCode))
            throw new CustomException("Document Type is required.", 400);
        if (string.IsNullOrWhiteSpace(input.DocumentName))
            throw new CustomException("Document Name is required.", 400);
        // Matches the Document Request flow's own "Please enter Justification" requirement
        // (document-request-form.ts) -- this path is the direct-create equivalent of that
        // form, so it carries the same requirement.
        if (string.IsNullOrWhiteSpace(input.Justification))
            throw new CustomException("Rationale is required.", 400);

        // Request-driven creation skips this check because the Request itself was already
        // vetted before approval; this path takes freshly-typed, unvetted input instead.
        // Skipped entirely when ParentDocumentId is set -- a Revision/Obsoletion's child document
        // is *expected* to share its parent's Title (it's the same document, just a new version;
        // the parent itself -- almost always standalone -- would otherwise always trip this).
        if (input.ParentDocumentId == null)
        {
            var duplicateCount = await _common.ExecuteScalarAsync<int>(@"
                SELECT COUNT(1) FROM Documents
                WHERE CompanyId = @CompanyId AND Title = @Title AND IsDeleted = FALSE;",
                new { CompanyId = companyId, Title = input.DocumentName }, transaction);
            if (duplicateCount > 0)
                throw new CustomException("A document with this name already exists.", 409);
        }

        var reviewYears = await _common.QueryFirstOrDefaultAsync<int?>(@"
            SELECT ReviewPeriodYears
            FROM DocumentReviewPolicies
            WHERE DocumentTypeCode = @DocumentTypeCode
              AND CompanyId = @CompanyId
              AND IsActive = TRUE AND IsDeleted = FALSE
            LIMIT 1;",
            new { input.DocumentTypeCode, CompanyId = companyId }, transaction);

        DateTime? nextReviewDate = null;
        if (reviewYears.HasValue && reviewYears.Value > 0)
            nextReviewDate = DateTime.Now.AddYears(reviewYears.Value);

        // The number is issued here, as the document comes into existence, and never changes.
        //
        // BL-001 reads "assigned upon final approval of the Request for Creation/Revision", and
        // this path has no Request to approve -- it is the direct-creation screen. The client has
        // confirmed the rule for it: assign and lock the next available number immediately upon
        // draft initiation, so the number is on screen and in the document from the start.
        //
        // A draft that is later abandoned, or a document that is rejected, keeps its number: it
        // is retained rather than reused, and the gap it leaves in the series is deliberate -- an
        // explicit record that a document existed there. GenerateDocumentNumberAsync produces
        // that behaviour already, since it takes the highest number issued in the cabinet and
        // adds one, and a discarded document keeps its row.
        //
        // A Revision or Obsoletion is excluded: it works on a document that already has a number
        // and must keep it (BL-001 issues one number per document, not per version).
        string documentNumber = input.ParentDocumentId == null
            ? await GenerateDocumentNumberAsync(
                companyId,
                NullIfBlank(input.DivisionCode),
                NullIfBlank(input.DepartmentCode),
                NullIfBlank(input.SubDepartmentCode),
                input.DocumentTypeCode,
                parentDocumentId: null,
                NullIfBlank(input.BusinessDomainCode),
                transaction)
            : null;

        var documentId = await _common.ExecuteScalarAsync<int>(@"
            INSERT INTO Documents
            (
                CompanyId, DocumentNumber, ParentDocumentId, DocumentTypeCode, Title, NextReviewDate, DivisionCode,
                DepartmentCode, SubDepartmentCode, BusinessDomainCode, Justification, ActivityTypeCode, CreatedBy, LastModifiedBy
            )
            VALUES
            (
                @CompanyId, @DocumentNumber, @ParentDocumentId, @DocumentTypeCode, @Title, @NextReviewDate, @DivisionCode,
                @DepartmentCode, @SubDepartmentCode, @BusinessDomainCode, @Justification, @ActivityTypeCode, @CreatedBy, @LastModifiedBy
            )
            RETURNING Id;",
            new
            {
                CompanyId = companyId,
                DocumentNumber = documentNumber,
                input.ParentDocumentId,
                // Creation / Revision / Obsoletion. Revision and Obsoletion both set
                // ParentDocumentId, so without this the two are indistinguishable afterwards --
                // which is what sent an Obsoletion into the training workflow.
                input.ActivityTypeCode,
                input.DocumentTypeCode,
                Title = input.DocumentName,
                NextReviewDate = nextReviewDate,
                DivisionCode = NullIfBlank(input.DivisionCode),
                DepartmentCode = NullIfBlank(input.DepartmentCode),
                SubDepartmentCode = NullIfBlank(input.SubDepartmentCode),
                BusinessDomainCode = NullIfBlank(input.BusinessDomainCode),
                input.Justification,
                CreatedBy = empCode,
                LastModifiedBy = empCode
            }, transaction);

        // A direct Revision/Obsoletion's version is seeded from the version being revised, but it
        // must also account for earlier ATTEMPTS at that same revision.
        //
        // Two numbers matter:
        //   * the parent's own active version -- what is actually being revised. A revision is a
        //     new major release of it ("1.1" -> "2.0").
        //   * the highest version anywhere in this document's chain. A revision that was reverted
        //     during approval, or is still in flight, has already claimed a number.
        //
        // When the major bump lands on a number the chain has already used, this is another
        // attempt at the same revision, so it continues with a minor bump -- exactly how a
        // reverted document's own resubmission is numbered (PromoteVersionAfterReworkAsync,
        // "1.0" -> "1.1").
        //
        // Observed directly: SOP-009 went 1.0 -> reverted -> 1.1 -> effective, was revised into
        // SOP-009-A (2.0), and THAT revision was reverted. The next revision must therefore be
        // 2.1. Reading only the parent gave 2.0 again (the reverted attempt and the new one are
        // both raised against the same still-effective parent, so both read 1.1); taking the
        // chain's highest alone gave 3.0, skipping a major release that was never issued.
        string newVersion = "1.0";
        if (input.ParentDocumentId.HasValue)
        {
            newVersion = await ResolveNextVersionForDocumentAsync(companyId, input.ParentDocumentId.Value, transaction);
        }

        await _common.ExecuteAsync(@"
            INSERT INTO DocumentVersions
            (
                CompanyId, DocumentId, Version, VersionType, CreatedBy, LastModifiedBy
            )
            VALUES
            (
                @CompanyId, @DocumentId, @Version, 1, @CreatedBy, @LastModifiedBy
            );",
            new { CompanyId = companyId, DocumentId = documentId, Version = newVersion, CreatedBy = empCode, LastModifiedBy = empCode }, transaction);

        await _common.ExecuteAsync(@"
            INSERT INTO DocumentStateHistory
            (
                CompanyId, DocumentId, ToStateId, ChangedBy
            )
            VALUES
            (
                @CompanyId, @DocumentId, 1, @ChangedBy
            );",
            new { CompanyId = companyId, DocumentId = documentId, ChangedBy = empCode }, transaction);

        // A direct Revision/Obsoletion (ParentDocumentId set) needs its parent's own lifecycle
        // state to reflect the action just completed -- see TransitionParentDocumentStateAsync.
        if (input.ParentDocumentId.HasValue)
        {
            await TransitionParentDocumentStateAsync(companyId, input.ParentDocumentId.Value, input.ActivityTypeCode, empCode, transaction);
        }

        return documentId;
    }

    // Shared by CreateBareDocumentForSubmissionAsync (direct Revision/Obsoletion, this class) and
    // DocumentRequestComponent.CreateDocumentFromApprovedRequestAsync (request-driven Revision/
    // Obsoletion) -- both create a new child Document via ParentDocumentId and need the SAME
    // "transition the parent's own state" side effect once that child exists. Previously this
    // logic only existed inline in the request-driven path; factored out here so the direct path
    // doesn't duplicate it.
    public async Task TransitionParentDocumentStateAsync(int companyId, int parentDocumentId, string? activityTypeCode, string empCode, IDbTransaction transaction)
    {
        // Obsoletion is deliberately NOT here any more. BL-012 ("Upon final approval of the
        // Obsoletion Request, the document status is changed to Inactive") and the Document
        // Obsoletion Process Map ("Once RDO is marked 'QA Approved' ... System 'inactive' the
        // Document") both put it at final approval -- this method runs while the child document
        // is still being CREATED, i.e. at submission. Retiring the document here meant it went
        // Obsolete before any approver saw the request, and a rejection left it Obsolete with no
        // way back. See CompleteObsoletionAsync, called from HandlePostApprovalAsync.
        //
        // Revision keeps its existing timing on purpose: no rule in the FSD states when a revised
        // document becomes REVISED, and the client signed this behaviour off (sheet item 41).
        string? parentTargetStateCode = activityTypeCode switch
        {
            "DRT-0002" => "REVISED",  // Revision of existing document
            _ => null
        };

        if (parentTargetStateCode == null)
            return;

        await _common.ExecuteAsync(@"
            INSERT INTO DocumentStateHistory
            (
                CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy
            )
            VALUES
            (
                @CompanyId, @ParentDocumentId,
                (SELECT ToStateId FROM DocumentStateHistory WHERE DocumentId = @ParentDocumentId ORDER BY ChangedAt DESC, Id DESC LIMIT 1),
                (SELECT Id FROM DocumentStates WHERE Code = @TargetStateCode),
                @EmpCode
            )",
        new
        {
            companyId,
            ParentDocumentId = parentDocumentId,
            TargetStateCode = parentTargetStateCode,
            EmpCode = empCode
        }, transaction);
    }

    // Bumps the major component of a Version string (e.g. "1.0" -> "2.0"), resetting the minor
    // component to 0. Identical logic to DocumentRequestComponent.IncrementMajorVersion (kept as
    // a separate copy there rather than refactored into one shared method, since it's a tiny,
    // self-contained static helper and this is the only other call site) -- used to seed a
    // direct Revision/Obsoletion's version from its parent document's current version.
    // Bumps the minor component of a version (e.g. "1.0" -> "1.1"). Used when a document that was
    // reverted for rework is resubmitted, so the resubmission carries a distinct version number
    // from the attempt the approver sent back. Same logic as
    // DocumentRequestComponent.IncrementMinorVersion, which does this for Requests.
    private static string IncrementMinorVersion(string? current)
    {
        if (!string.IsNullOrWhiteSpace(current))
        {
            var parts = current.Split('.');
            if (parts.Length == 2 && int.TryParse(parts[0], out int major) && int.TryParse(parts[1], out int minor))
                return $"{major}.{minor + 1}";
        }
        return "1.0";
    }

    private static string IncrementMajorVersion(string? current)
    {
        if (!string.IsNullOrWhiteSpace(current))
        {
            var parts = current.Split('.');
            if (parts.Length == 2 && int.TryParse(parts[0], out int major))
                return $"{major + 1}.0";
        }
        return "1.0";
    }

    // Picks the version number for a new Revision/Obsoletion.
    //
    // parentVersion is the version being revised, chainVersion the highest already used anywhere
    // in that document's chain. Normally the revision is the next major release of the parent
    // ("1.1" -> "2.0"). But if the chain has already reached that number, an earlier attempt at
    // this same revision already claimed it -- typically one that was reverted during approval, or
    // is still in flight -- so this attempt continues from there with a minor bump ("2.0" -> "2.1")
    // instead of jumping a major release nobody ever issued.

    /// <summary>
    /// The version number a new revision of <paramref name="documentId"/> should carry.
    ///
    /// Extracted from CreateBareDocumentForSubmissionAsync so the revision path -- which no
    /// longer creates a document of its own -- numbers versions by exactly the same rules
    /// instead of a second copy of them that could drift.
    /// </summary>
    private async Task<string> ResolveNextVersionForDocumentAsync(int companyId, int documentId, IDbTransaction transaction)
    {
        string newVersion = "1.0";
        var parentVersion = await _common.ExecuteScalarAsync<string>(@"
            SELECT Version FROM DocumentVersions
            WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND VersionType IN (1, 2) AND IsActive = TRUE
            ORDER BY VersionType DESC, CreatedAt DESC LIMIT 1;",
            new { DocumentId = documentId, CompanyId = companyId }, transaction);

        // Highest number already claimed in the whole chain: walk up to the root, then back down
        // through every descendant, counting both issued document versions and the versions other
        // requests have already proposed against it. Ordered numerically by major then minor --
        // a plain string sort would put "10.0" before "9.0".
        var chainVersion = await _common.ExecuteScalarAsync<string>(@"
            WITH RECURSIVE Ancestors AS (
                SELECT Id, ParentDocumentId, 0 AS Depth
                FROM Documents WHERE Id = @DocumentId AND CompanyId = @CompanyId
                UNION ALL
                SELECT d.Id, d.ParentDocumentId, a.Depth + 1
                FROM Documents d
                INNER JOIN Ancestors a ON d.Id = a.ParentDocumentId
                WHERE d.CompanyId = @CompanyId
            ),
            RootDoc AS (SELECT Id AS RootId FROM Ancestors ORDER BY Depth DESC LIMIT 1),
            Chain AS (
                SELECT r.RootId AS Id FROM RootDoc r
                UNION ALL
                SELECT d.Id FROM Documents d
                INNER JOIN Chain c ON d.ParentDocumentId = c.Id
                WHERE d.CompanyId = @CompanyId
            ),
            Claimed AS (
                SELECT dv.Version AS Version
                FROM DocumentVersions dv
                INNER JOIN Chain c ON c.Id = dv.DocumentId
                WHERE dv.CompanyId = @CompanyId AND COALESCE(dv.IsDeleted, FALSE) = FALSE
                UNION ALL
                SELECT dr.RowVersion AS Version
                FROM DocumentRequests dr
                INNER JOIN Chain c ON c.Id = dr.ParentDocumentId
                WHERE dr.CompanyId = @CompanyId AND COALESCE(dr.IsDeleted, FALSE) = FALSE
            )
            SELECT Version FROM Claimed
            WHERE Version ~ '^[0-9]+\.[0-9]+$'
            ORDER BY split_part(Version, '.', 1)::int DESC,
                     split_part(Version, '.', 2)::int DESC
            LIMIT 1;",
            new { DocumentId = documentId, CompanyId = companyId }, transaction);

        newVersion = ResolveNextRevisionVersion(parentVersion, chainVersion);
        return newVersion;
    }

    /// <summary>
    /// Opens a new draft version on a document that is being revised.
    ///
    /// A revision is a new VERSION of the same document (BL-004/005/006), not a new document,
    /// so there is no Documents row to create and no number to mint -- the document keeps the
    /// number it was issued (BL-001), and BL-003 keeps the "-A" suffix free for Annexures.
    ///
    /// The effective version is left alone: the document stays in force while its revision is
    /// under review, and MakeDocumentEffectiveAsync archives the old row and promotes this one
    /// at final approval.
    ///
    /// Idempotent. A document sent back for rework already has its draft row, and resubmitting
    /// must continue on that row rather than open a second one.
    /// </summary>
    public async Task<string> OpenRevisionDraftVersionAsync(
        int companyId, int documentId, string empCode, IDbTransaction transaction, string? proposedVersion = null)
    {
        var existing = await _common.ExecuteScalarAsync<string>(@"
            SELECT Version FROM DocumentVersions
            WHERE CompanyId = @CompanyId AND DocumentId = @DocumentId AND VersionType = 1
            ORDER BY Id DESC LIMIT 1;",
            new { CompanyId = companyId, DocumentId = documentId }, transaction);

        if (!string.IsNullOrWhiteSpace(existing))
            return existing;

        // A revision opened because its Request was approved takes the version that Request
        // proposed. Resolving it again here counted the Request's own proposal (2.0) as "already
        // claimed" and bumped to 2.1 -- the draft then disagreed with the version the initiator
        // had been shown and the approvers had signed off on. Only the direct path, which has no
        // Request, still resolves it from the chain.
        var newVersion = System.Text.RegularExpressions.Regex.IsMatch(proposedVersion ?? "", @"^\d+\.\d+$")
            ? proposedVersion!
            : await ResolveNextVersionForDocumentAsync(companyId, documentId, transaction);

        await _common.ExecuteAsync(@"
            INSERT INTO DocumentVersions
            (
                CompanyId, DocumentId, Version, VersionType, Content, IsActive, CreatedBy, LastModifiedBy
            )
            SELECT
                @CompanyId, @DocumentId, @Version, 1, Content, TRUE, @UserId, @UserId
            FROM DocumentVersions
            WHERE CompanyId = @CompanyId AND DocumentId = @DocumentId AND VersionType = 2
            ORDER BY Id DESC LIMIT 1;",
            new { CompanyId = companyId, DocumentId = documentId, Version = newVersion, UserId = empCode }, transaction);

        // No effective row to copy from (a document still in its first approval round). Start
        // the draft empty rather than silently writing nothing at all.
        await _common.ExecuteAsync(@"
            INSERT INTO DocumentVersions
            (
                CompanyId, DocumentId, Version, VersionType, IsActive, CreatedBy, LastModifiedBy
            )
            SELECT @CompanyId, @DocumentId, @Version, 1, TRUE, @UserId, @UserId
            WHERE NOT EXISTS (
                SELECT 1 FROM DocumentVersions
                WHERE CompanyId = @CompanyId AND DocumentId = @DocumentId AND VersionType = 1
            );",
            new { CompanyId = companyId, DocumentId = documentId, Version = newVersion, UserId = empCode }, transaction);

        return newVersion;
    }
    /// <summary>
    /// A cabinet code the user left unset, as NULL rather than an empty string.
    ///
    /// Documents has composite foreign keys onto the cabinet tables. Postgres skips such a key
    /// when any of its columns is NULL, which is what allows a document to be filed against a
    /// department that has no sub-departments. An empty string is not NULL, so the key is
    /// enforced and the insert fails with 23503 -- which is exactly what happened the moment the
    /// cabinet contained a department with nothing underneath it.
    /// </summary>

    /// <summary>
    /// Says which piece of Approval Workflow Authorities configuration is missing, in terms the
    /// person reading it can act on: the document type by NAME, the cabinet they chose, and
    /// whether the gap is a missing policy or a policy with nobody in it.
    ///
    /// Pass <paramref name="policyId"/> when a policy was found but carries no approvers.
    /// </summary>
    private async Task<string> DescribeWorkflowGapAsync(
        int companyId, dynamic doc, int? policyId, IDbTransaction transaction)
    {
        var typeCode = Convert.ToString(doc?.documenttypecode) ?? "";

        var typeName = await _common.ExecuteScalarAsync<string>(@"
            SELECT Name FROM DocumentTypes
            WHERE CompanyId = @CompanyId AND Code = @Code LIMIT 1;",
            new { CompanyId = companyId, Code = typeCode }, transaction);

        var labelled = string.IsNullOrWhiteSpace(typeName) ? typeCode : typeName;

        // The cabinet as the user picked it, by name, skipping levels they left unset.
        // Joined here rather than in SQL: the names are plain data and this keeps quoting out
        // of a verbatim SQL string.
        var names = new List<string>();
        foreach (var (table, code) in new[]
        {
            ("Divisions", Convert.ToString(doc?.divisioncode) ?? ""),
            ("Departments", Convert.ToString(doc?.departmentcode) ?? ""),
            ("SubDepartments", Convert.ToString(doc?.subdepartmentcode) ?? ""),
        })
        {
            if (string.IsNullOrWhiteSpace(code)) continue;
            var n = await _common.ExecuteScalarAsync<string>(
                $"SELECT Name FROM {table} WHERE CompanyId = @CompanyId AND Code = @Code LIMIT 1;",
                new { CompanyId = companyId, Code = code }, transaction);
            if (!string.IsNullOrWhiteSpace(n)) names.Add(n);
        }

        var cabinet = string.Join(" / ", names);
        var where = string.IsNullOrWhiteSpace(cabinet) ? "" : $" in {cabinet}";

        if (policyId.HasValue)
            return $"The approval workflow for {labelled}{where} has no approvers configured. "
                 + "Please add them under Approval Workflow Authorities.";

        return $"No approval workflow is configured for {labelled}{where}. "
             + "Please set one up under Approval Workflow Authorities before submitting.";
    }
    private static string? NullIfBlank(string? code) =>
        string.IsNullOrWhiteSpace(code) ? null : code.Trim();

    /// <summary>
    /// Everyone who took part in the approval of this document's latest Revision / Obsoletion: the approvers of its document workflow
    /// and of the Request workflow behind it (every step, ad-hoc approvers included; a step handed over by a Responsibility Transfer
    /// already names the person it was handed to). Used to tell all of them when the document is revised or obsoleted.
    /// </summary>
    private async Task<List<string>> GetWorkflowParticipantsAsync(int companyId, int documentId, IDbTransaction tx)
    {
        var codes = await _common.QueryAsync<string>(@"
            SELECT DISTINCT TRIM(wes.AssignedUserId)
            FROM WorkflowExecutionSteps wes
            WHERE wes.CompanyId = @CompanyId
              AND COALESCE(TRIM(wes.AssignedUserId), '') <> ''
              AND wes.WorkflowExecutionId IN (
                    (SELECT we.Id FROM WorkflowExecutions we
                      WHERE we.CompanyId = @CompanyId AND we.EntityType = 'Document' AND we.EntityId = @DocumentId
                      ORDER BY we.Id DESC LIMIT 1),
                    (SELECT we.Id FROM WorkflowExecutions we
                      WHERE we.CompanyId = @CompanyId AND we.EntityType = 'Request'
                        AND we.EntityId = (SELECT r.Id FROM DocumentRequests r
                                            WHERE r.CompanyId = @CompanyId AND r.ParentDocumentId = @DocumentId
                                            ORDER BY r.Id DESC LIMIT 1)
                      ORDER BY we.Id DESC LIMIT 1));",
            new { CompanyId = companyId, DocumentId = documentId }, tx);

        return codes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
    }

    /// <summary>
    /// Who is told when an item is Rejected or Reverted for rework in a workflow: the initiator(s) and every approver who had already approved
    /// it (the earlier steps of the same workflow), as <c>Initiators</c> and <c>PreviousApprovers</c>. The person who took the action is left
    /// out: they know. <paramref name="entityType"/> is "Document" or "Request"; <paramref name="initiatorCodes"/> are initiators the caller
    /// already knows (for example the creator recorded on the item).
    /// </summary>
    public async Task<(List<string> Initiators, List<string> PreviousApprovers)> GetRejectRevertRecipientsAsync(
        int companyId, long executionId, string entityType, int entityId, string? actorCode,
        IEnumerable<string?> initiatorCodes, IDbTransaction? tx)
    {
        var initiators = new List<string>();
        foreach (var c in initiatorCodes) AddRecipient(initiators, c);

        // Whoever submitted this workflow is its initiator...
        AddRecipient(initiators, await _common.ExecuteScalarAsync<string>(
            "SELECT StartedBy FROM WorkflowExecutions WHERE Id = @ExecutionId AND CompanyId = @CompanyId;",
            new { ExecutionId = (int)executionId, CompanyId = companyId }, tx));

        // ...and so is whoever raised the Request behind a document (a revision's own request, else the creation request).
        if (string.Equals(entityType, "Document", StringComparison.OrdinalIgnoreCase))
        {
            AddRecipient(initiators, await _common.ExecuteScalarAsync<string>(@"
                SELECT r.CreatedBy FROM DocumentRequests r
                JOIN Documents d ON d.Id = @DocumentId AND d.CompanyId = r.CompanyId
                WHERE r.CompanyId = @CompanyId AND (r.ParentDocumentId = d.Id OR r.Id = d.RequestId)
                ORDER BY CASE WHEN r.ParentDocumentId = d.Id THEN 0 ELSE 1 END, r.Id DESC
                LIMIT 1;",
                new { DocumentId = entityId, CompanyId = companyId }, tx));
        }

        // Previous approvers: the steps of THIS workflow already decided "Approved" (the step being rejected / reverted is not one of them).
        var approvers = await _common.QueryAsync<string>(@"
            SELECT DISTINCT TRIM(wes.AssignedUserId)
            FROM WorkflowExecutionSteps wes
            WHERE wes.CompanyId = @CompanyId AND wes.WorkflowExecutionId = @ExecutionId
              AND LOWER(COALESCE(wes.Decision, '')) = 'approved'
              AND COALESCE(TRIM(wes.AssignedUserId), '') <> '';",
            new { ExecutionId = (int)executionId, CompanyId = companyId }, tx);
        var previous = new List<string>();
        foreach (var a in approvers) AddRecipient(previous, a);

        var actor = (actorCode ?? "").Trim().TrimStart('0');
        bool IsActor(string c) => actor.Length > 0 && string.Equals(c.Trim().TrimStart('0'), actor, StringComparison.OrdinalIgnoreCase);
        initiators.RemoveAll(IsActor);
        previous.RemoveAll(c => IsActor(c) || initiators.Any(i => string.Equals(i.TrimStart('0'), c.TrimStart('0'), StringComparison.OrdinalIgnoreCase)));
        return (initiators, previous);
    }

    /// <summary>The Rejected / Reverted notifications: the initiators get the usual wording, the previous approvers the "a document you approved" one.</summary>
    public static List<(NotificationScenario Scenario, int DocumentId, string Recipient, Dictionary<string, string> Placeholders)> BuildRejectRevertNotifications(
        NotificationScenario scenario, int documentId, List<string> initiators, List<string> previousApprovers,
        string docName, string version, string approver, string observation)
    {
        Dictionary<string, string> Placeholders(bool forApprover)
        {
            var p = new Dictionary<string, string>
            {
                { "Doc Name", docName }, { "V#", version }, { "Approver", approver }, { "Observation", observation }
            };
            if (forApprover) p["Audience"] = "Approver";
            return p;
        }

        var list = new List<(NotificationScenario, int, string, Dictionary<string, string>)>();
        foreach (var i in initiators) list.Add((scenario, documentId, i, Placeholders(false)));
        foreach (var a in previousApprovers) list.Add((scenario, documentId, a, Placeholders(true)));
        return list;
    }

    // Adds a person to a recipient list once: the same person under different zero-padding (000100012 / 100012) is one person.
    private static void AddRecipient(List<string> recipients, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        var c = code.Trim();
        if (!recipients.Any(r => string.Equals(r.TrimStart('0'), c.TrimStart('0'), StringComparison.OrdinalIgnoreCase)))
            recipients.Add(c);
    }

    // ==================================================================================================================
    // Periodic review: "Re-approve" without change
    // ==================================================================================================================

    /// <summary>A document whose Next Review Date is within this many days (or already past) is due for review.</summary>
    public const int ReviewDueWindowDays = 60;

    // The latest state of the document is EFFECTIVE (nothing -- a revision, an obsoletion, a rejection -- is in progress on it) and its
    // Next Review Date is within the window. Alias: doc (Documents or Vw_Documents).
    public const string ReviewDueSql = @"
        doc.CompanyId = @CompanyId AND doc.IsDeleted = FALSE AND doc.IsActive = TRUE
        AND doc.NextReviewDate IS NOT NULL
        AND doc.NextReviewDate <= CURRENT_DATE + @WindowDays
        AND (
            SELECT ds.Code
            FROM DocumentStateHistory dsh
            JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
            WHERE dsh.DocumentId = doc.Id AND dsh.CompanyId = doc.CompanyId
            ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
        ) = 'EFFECTIVE'";

    // Who may re-approve a document that is due for review (and so sees it in "Due for Review"):
    //  * an approver of the document's approval workflow: a step of the latest COMPLETED document workflow is assigned to them (every step,
    //    ad-hoc approvers included; a step handed over by a Responsibility Transfer already names the person it went to);
    //  * for a document that has NO completed workflow at all -- one that was uploaded (bulk upload / import) straight in as Effective, so nobody
    //    ever approved it -- the person who uploaded it. Without this such a document appeared on the Dashboard (Documents Approaching Review)
    //    but in nobody's Due for Review list, and could not be re-approved by anyone.
    public const string ReviewApproverSql = @"
        (EXISTS (
            SELECT 1 FROM WorkflowExecutionSteps wes
            WHERE wes.CompanyId = doc.CompanyId
              AND wes.WorkflowExecutionId = (
                    SELECT we.Id FROM WorkflowExecutions we
                    WHERE we.CompanyId = doc.CompanyId AND we.EntityType = 'Document' AND we.EntityId = doc.Id
                      AND we.Status = 'Completed'
                    ORDER BY we.Id DESC LIMIT 1)
              AND LTRIM(RTRIM(wes.AssignedUserId::text), '0') = LTRIM(RTRIM(@EmpCode::text), '0'))
         OR (NOT EXISTS (
                    SELECT 1 FROM WorkflowExecutions we0
                    WHERE we0.CompanyId = doc.CompanyId AND we0.EntityType = 'Document' AND we0.EntityId = doc.Id
                      AND we0.Status = 'Completed')
             AND LTRIM(RTRIM(doc.CreatedBy::text), '0') = LTRIM(RTRIM(@EmpCode::text), '0')))";

    /// <summary>The Dashboard's "Documents Approaching Review": exactly the documents the person would find in Due for Review (same rule), nearest first.</summary>
    public async Task<List<DashboardDocumentReviewDto>> GetDocumentsApproachingReviewForDashboardAsync(int companyId, string empCode, int limit = 10)
    {
        var rows = await _common.QueryAsync<DashboardDocumentReviewDto>($@"
            SELECT doc.Id AS DocumentId, doc.DocumentNumber, doc.Title,
                   doc.NextReviewDate::timestamp AS NextReviewDate,
                   (doc.NextReviewDate::date - CURRENT_DATE)::int AS DaysUntilReview
            FROM Vw_Documents doc
            WHERE {ReviewDueSql} AND {ReviewApproverSql}
            ORDER BY doc.NextReviewDate ASC
            LIMIT {Math.Clamp(limit, 1, 50)};",
            new { CompanyId = companyId, EmpCode = empCode, WindowDays = ReviewDueWindowDays });
        return rows.ToList();
    }

    /// <summary>Documents due for review that the signed-in person may re-approve (My Approvals - Documents, "Due for Review" tab).</summary>
    public async Task<PaginationResult<dynamic>> GetDocumentsDueForReviewAsync(GetDocumentsPendingApprovalDto input)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int CompanyId = int.Parse(_CompanyId);
        var empCode = _utilities.GetEmpCodeForHCMS(_utilities.GetEmpid(_clientContextService.GetClientIP()).ToString());

        var whereClause = $@"
            WHERE {ReviewDueSql}
              AND {ReviewApproverSql}
              AND (@DocumentTypeCode IS NULL OR @DocumentTypeCode = '' OR doc.DocumentTypeCode = @DocumentTypeCode)
              AND (@DivisionCode IS NULL OR @DivisionCode = '' OR doc.DivisionCode = @DivisionCode)
              AND (@DepartmentCode IS NULL OR @DepartmentCode = '' OR doc.DepartmentCode = @DepartmentCode)
              AND (@SubDepartmentCode IS NULL OR @SubDepartmentCode = '' OR doc.SubDepartmentCode = @SubDepartmentCode)
              AND (@BusinessDomainCode IS NULL OR @BusinessDomainCode = '' OR doc.BusinessDomainCode = @BusinessDomainCode)";

        if (!string.IsNullOrWhiteSpace(input.SearchText))
        {
            var search = input.SearchText.Replace("'", "''").ToUpper();
            whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
        }

        string sortColumn = input.SortColumn?.ToUpper() switch
        {
            "DOCUMENTNUMBER" => "doc.DocumentNumber",
            "TITLE" or "DOCUMENTNAME" => "doc.Title",
            "VERSION" => "dv.Version",
            _ => "doc.NextReviewDate"
        };
        string sortDirection = input.SortBy?.ToUpper() == "DESC" ? "DESC" : "ASC";
        int pageSize = input.PageSize > 0 ? input.PageSize : 10;
        int offset = (Math.Max(input.PageNumber, 1) - 1) * pageSize;

        string fromSql = @"
            FROM Vw_Documents doc
            LEFT JOIN LATERAL (
                SELECT v.Version FROM DocumentVersions v
                WHERE v.DocumentId = doc.Id AND v.CompanyId = doc.CompanyId
                  AND v.VersionType = 2 AND v.IsActive = TRUE AND COALESCE(v.IsDeleted, FALSE) = FALSE
                ORDER BY v.Id DESC LIMIT 1
            ) dv ON TRUE
            LEFT JOIN LATERAL (
                SELECT p.ReviewPeriodYears FROM DocumentReviewPolicies p
                WHERE p.CompanyId = doc.CompanyId AND p.DocumentTypeCode = doc.DocumentTypeCode
                  AND p.IsActive = TRUE AND p.IsDeleted = FALSE
                ORDER BY p.Id DESC LIMIT 1
            ) rp ON TRUE
            LEFT JOIN LATERAL (
                SELECT r.ReviewedAt, r.ReviewedBy FROM DocumentReviews r
                WHERE r.DocumentId = doc.Id AND r.CompanyId = doc.CompanyId AND r.IsDeleted = FALSE
                ORDER BY r.Id DESC LIMIT 1
            ) lr ON TRUE";

        string dataSql = $@"
            SELECT doc.Id, doc.DocumentNumber, doc.Title, doc.DocumentType, doc.DocumentTypeCode,
                   doc.Company, doc.Division, doc.Department, doc.SubDepartment, doc.BusinessDomain,
                   dv.Version,
                   doc.NextReviewDate::text AS NextReviewDate,
                   (doc.NextReviewDate - CURRENT_DATE) AS DaysLeft,
                   rp.ReviewPeriodYears,
                   lr.ReviewedAt AS LastReviewedAt,
                   (SELECT LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' || COALESCE(e.midname, '') || ' ' || COALESCE(e.lastname, '')))
                      FROM public.tblEmployee e
                     WHERE LTRIM(RTRIM(e.empcode::text), '0') = LTRIM(RTRIM(lr.ReviewedBy::text), '0') AND e.CompanyId = doc.CompanyId
                     LIMIT 1) AS LastReviewedBy
            {fromSql}
            {whereClause}
            ORDER BY {sortColumn} {sortDirection}, doc.Id
            OFFSET {offset} ROWS FETCH NEXT {pageSize} ROWS ONLY;";

        string countSql = $@"SELECT COUNT(1) {fromSql} {whereClause};";

        var queryParams = new
        {
            CompanyId,
            EmpCode = empCode,
            WindowDays = ReviewDueWindowDays,
            input.DocumentTypeCode,
            input.DivisionCode,
            input.DepartmentCode,
            input.SubDepartmentCode,
            input.BusinessDomainCode
        };

        var items = (await _common.QueryAsync<dynamic>(dataSql, queryParams)).ToList();
        var total = await _common.ExecuteScalarAsync<int>(countSql, queryParams);
        return new PaginationResult<dynamic> { Items = items, TotalCount = total };
    }

    /// <summary>How many documents are due for review that the signed-in person may re-approve (the tab badge).</summary>
    public async Task<int> GetDocumentsDueForReviewCountAsync()
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int CompanyId = int.Parse(_CompanyId);
        var empCode = _utilities.GetEmpCodeForHCMS(_utilities.GetEmpid(_clientContextService.GetClientIP()).ToString());

        return await _common.ExecuteScalarAsync<int>($@"
            SELECT COUNT(1) FROM Vw_Documents doc
            WHERE {ReviewDueSql} AND {ReviewApproverSql};",
            new { CompanyId, EmpCode = empCode, WindowDays = ReviewDueWindowDays });
    }

    // Review Years of a document type (Misc Policies > Document Review); null when none is configured.
    private async Task<int?> ResolveReviewYearsAsync(int companyId, string? documentTypeCode, IDbTransaction tx)
    {
        var years = await _common.QueryFirstOrDefaultAsync<int?>(@"
            SELECT ReviewPeriodYears FROM DocumentReviewPolicies
            WHERE CompanyId = @CompanyId AND DocumentTypeCode = @DocumentTypeCode
              AND IsActive = TRUE AND IsDeleted = FALSE
            ORDER BY Id DESC LIMIT 1;",
            new { CompanyId = companyId, DocumentTypeCode = documentTypeCode }, tx);
        return years is > 0 ? years : null;
    }

    /// <summary>
    /// Periodic review without change: an approver of the document's workflow re-approves it. The document stays at the version in
    /// force (no new version, no workflow), the review is recorded, and the Next Review Date moves on by the document type's Review
    /// Years from today. Returns the new Next Review Date (yyyy-MM-dd).
    /// </summary>
    public async Task<string> ReapproveDocumentForReviewAsync(ReapproveDocumentReviewDto input)
    {
        await using var transaction = await _common.BeginTransactionAsync();

        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int CompanyId = int.Parse(_CompanyId);
        var empCode = _utilities.GetEmpCodeForHCMS(_utilities.GetEmpid(_clientContextService.GetClientIP()).ToString());

        // The row is locked for the rest of this transaction: two approvers re-approving at the same moment are taken one after the other, and
        // the second finds the date already moved on (below) instead of recording a second review.
        var doc = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT Id, DocumentNumber, DocumentTypeCode, NextReviewDate::timestamp AS NextReviewDate
            FROM Documents
            WHERE Id = @DocumentId AND CompanyId = @CompanyId AND IsDeleted = FALSE
            FOR UPDATE;",
            new { input.DocumentId, CompanyId }, transaction);

        if (doc == null)
            throw new CustomException("Document not found.", 404);

        var due = await _common.ExecuteScalarAsync<bool>($@"
            SELECT EXISTS (SELECT 1 FROM Documents doc WHERE doc.Id = @DocumentId AND {ReviewDueSql});",
            new { input.DocumentId, CompanyId, WindowDays = ReviewDueWindowDays }, transaction);

        if (!due)
            throw new CustomException(
                "This document is not due for review: it is not in force, a revision or obsoletion is in progress on it, or its Next Review Date is more than "
                + $"{ReviewDueWindowDays} days away (it may already have been re-approved). Please refresh the list.", 409);

        var isApprover = await _common.ExecuteScalarAsync<bool>($@"
            SELECT EXISTS (SELECT 1 FROM Documents doc WHERE doc.Id = @DocumentId AND doc.CompanyId = @CompanyId AND {ReviewApproverSql});",
            new { input.DocumentId, CompanyId, EmpCode = empCode }, transaction);

        if (!isApprover)
            throw new CustomException("Only an approver from this document's approval workflow (or, for a document with no workflow, the person who uploaded it) can re-approve it.", 403);

        var typeCode = (string?)doc.documenttypecode;
        var years = await ResolveReviewYearsAsync(CompanyId, typeCode, transaction);
        if (years == null)
            throw new CustomException(
                "No review period (Review Years) is set for this document type, so the next review date cannot be worked out. "
                + "Set it under Misc Policies > Document Review.", 409);

        var effectiveVersion = await _common.ExecuteScalarAsync<string>(@"
            SELECT Version FROM DocumentVersions
            WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND VersionType = 2 AND IsActive = TRUE AND COALESCE(IsDeleted, FALSE) = FALSE
            ORDER BY Id DESC LIMIT 1;",
            new { input.DocumentId, CompanyId }, transaction);

        var previousDate = (DateTime?)doc.nextreviewdate;
        var newDate = DateTime.Today.AddYears(years.Value);

        await _common.ExecuteAsync(@"
            INSERT INTO DocumentReviews
                (CompanyId, DocumentId, Version, ReviewedBy, ReviewedAt, Remarks, PreviousNextReviewDate, NewNextReviewDate, ReviewPeriodYears)
            VALUES
                (@CompanyId, @DocumentId, @Version, @ReviewedBy, NOW(), @Remarks, @PreviousDate, @NewDate, @Years);",
            new
            {
                CompanyId,
                input.DocumentId,
                Version = effectiveVersion,
                ReviewedBy = empCode,
                Remarks = string.IsNullOrWhiteSpace(input.Remarks) ? null : input.Remarks.Trim(),
                PreviousDate = previousDate,
                NewDate = newDate,
                Years = years
            }, transaction);

        // Deliberately only the date: LastModifiedAt/By describe a change to the document, and nothing about it changed.
        await _common.ExecuteAsync(@"
            UPDATE Documents SET NextReviewDate = @NewDate
            WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
            new { NewDate = newDate, input.DocumentId, CompanyId }, transaction);

        await _auditLogComponent.LogActionAsync(CompanyId, empCode, "Document Re-approved at Periodic Review (no change)", "Document",
            input.DocumentId, _clientContextService.GetRequestIpAddress(), transaction: transaction);

        // Everyone who could have done this review -- the other approvers of the document's workflow -- and the initiator are told it was done
        // (any one approver may re-approve, so the rest would otherwise not know). The person who did it is not told their own action.
        var informed = new List<string>();
        var workflowApprovers = await _common.QueryAsync<string>(@"
            SELECT DISTINCT TRIM(wes.AssignedUserId)
            FROM WorkflowExecutionSteps wes
            WHERE wes.CompanyId = @CompanyId AND COALESCE(TRIM(wes.AssignedUserId), '') <> ''
              AND wes.WorkflowExecutionId = (
                    SELECT we.Id FROM WorkflowExecutions we
                    WHERE we.CompanyId = @CompanyId AND we.EntityType = 'Document' AND we.EntityId = @DocumentId AND we.Status = 'Completed'
                    ORDER BY we.Id DESC LIMIT 1);",
            new { CompanyId, input.DocumentId }, transaction);
        foreach (var approver in workflowApprovers) AddRecipient(informed, approver);

        // The initiator: whoever raised the Request behind the version in force (a revision's own request, else the creation request).
        var initiatorCode = await _common.ExecuteScalarAsync<string>(@"
            SELECT r.CreatedBy FROM DocumentRequests r
            JOIN Documents d ON d.Id = @DocumentId AND d.CompanyId = r.CompanyId
            WHERE r.CompanyId = @CompanyId
              AND (r.ParentDocumentId = d.Id OR r.Id = d.RequestId)
            ORDER BY CASE WHEN r.ParentDocumentId = d.Id THEN 0 ELSE 1 END, r.Id DESC
            LIMIT 1;",
            new { input.DocumentId, CompanyId }, transaction);
        AddRecipient(informed, initiatorCode);

        var documentTitle = await _common.ExecuteScalarAsync<string>(
            "SELECT Title FROM Documents WHERE Id = @DocumentId AND CompanyId = @CompanyId;", new { input.DocumentId, CompanyId }, transaction);

        await transaction.CommitAsync();

        var reviewer = (empCode ?? "").Trim();
        var reviewedPlaceholders = new Dictionary<string, string>
        {
            { "Doc Name", documentTitle ?? "Document" },
            { "V#", effectiveVersion ?? "Latest" },
            { "Approver", reviewer },
            { "Date", newDate.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture) }
        };
        var reviewNotifications = informed
            .Where(c => !string.Equals(c.TrimStart('0'), reviewer.TrimStart('0'), StringComparison.OrdinalIgnoreCase))
            .Select(c => (NotificationScenario.DocumentReviewReapproved, input.DocumentId, c, reviewedPlaceholders))
            .ToList();
        // After the commit and off this request: the review is done whether or not a mail server answers.
        if (reviewNotifications.Count > 0)
            _ = DispatchAuthorizationNotificationsInBackground(reviewNotifications, CompanyId);

        return newDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Snapshots a "Head of Division / Department / Sub-Department" policy step into the execution: the head(s) of that unit of
    /// the document's cabinet become ordinary approver steps starting at <paramref name="startOrder"/>, exactly like a step that
    /// names an employee (including a standing Responsibility Transfer). Returns how many steps were added; throws when no head
    /// can be found, so a document is never submitted with nobody to approve it.
    /// </summary>
    private async Task<int> InsertHeadApproverStepsAsync(
        int companyId, long executionId, int stepDefId, string headScope, int documentId, int startOrder,
        bool canAddAdHoc, IDbTransaction tx)
    {
        var heads = await WorkflowHeadResolver.ResolveAsync(
            _common, companyId, headScope, "Document", documentId, tx);

        int order = startOrder;
        foreach (var head in heads)
        {
            string actualUserId = head;
            var transferTo = await _common.ExecuteScalarAsync<string>(@"
                SELECT EmployeeTo FROM ResponsibilityTransfers
                WHERE EmployeeFrom = @EmpFrom
                AND CompanyId = @CompanyId AND Status = 2
                AND EffectiveDateFrom <= CURRENT_DATE
                AND (EffectiveDateTo IS NULL OR EffectiveDateTo >= CURRENT_DATE)
                ORDER BY Id DESC LIMIT 1;",
                new { EmpFrom = actualUserId, CompanyId = companyId }, tx);

            if (!string.IsNullOrEmpty(transferTo)) actualUserId = transferTo;

            await _common.ExecuteAsync(@"
                INSERT INTO WorkflowExecutionSteps (CompanyId, WorkflowExecutionId, StepDefinitionId, AssignedUserId, AssignedRoleId, AssignedDesignationId, StepOrder, Observation, IsActive, CanAddAdHocApprover)
                VALUES (@CompanyId, @ExecutionId, @StepDefId, @UserId, NULL, NULL, @StepOrder, '', FALSE, @CanAddAdHoc);",
                new { CompanyId = companyId, ExecutionId = executionId, StepDefId = stepDefId, UserId = actualUserId, StepOrder = order, CanAddAdHoc = canAddAdHoc }, tx);
            order++;
        }

        return order - startOrder;
    }

    private static string ResolveNextRevisionVersion(string? parentVersion, string? chainVersion)
    {
        var candidate = IncrementMajorVersion(parentVersion);
        return CompareVersions(chainVersion, candidate) >= 0
            ? IncrementMinorVersion(chainVersion)
            : candidate;
    }

    // Orders versions numerically by major then minor, so "9.0" sorts before "10.0". Anything
    // unparseable sorts lowest, which makes it lose to a real version rather than win by accident.
    private static int CompareVersions(string? left, string? right)
    {
        var (leftMajor, leftMinor) = ParseVersion(left);
        var (rightMajor, rightMinor) = ParseVersion(right);
        return leftMajor != rightMajor
            ? leftMajor.CompareTo(rightMajor)
            : leftMinor.CompareTo(rightMinor);
    }

    private static (int Major, int Minor) ParseVersion(string? version)
    {
        if (!string.IsNullOrWhiteSpace(version))
        {
            var parts = version.Split('.');
            if (parts.Length == 2 && int.TryParse(parts[0], out int major) && int.TryParse(parts[1], out int minor))
                return (major, minor);
        }
        return (0, 0);
    }

    // Prefills the Training Users table when starting a direct Revision/Obsoletion from an
    // existing document -- the same "start from what's already there, let the user adjust"
    // treatment already applied to Distribution List/Document Users/Document Attributes. Only
    // ever read (never written) outside a transaction, so no IDbTransaction parameter needed.
    public async Task<List<DocumentTrainingAssignmentDto>> GetDocumentTrainingAssignmentsByDocumentIdAsync(int documentId)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int companyId = int.Parse(_CompanyId);

        var rows = await _common.QueryAsync<DocumentTrainingAssignmentDto>(@"
            SELECT dut.EmployeeCode,
                   LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' || COALESCE(e.midname, '') || ' ' || COALESCE(e.lastname, ''))) AS EmployeeName,
                   r.Name AS Role,
                   dut.TrainingMode
            FROM DocumentUserTraining dut
            LEFT JOIN tblEmployee e ON LPAD(dut.EmployeeCode::text, 9, '0') = e.empCode AND e.CompanyId = @CompanyId
            LEFT JOIN TblEmpJobProfile ejp ON e.empid = ejp.empid AND COALESCE(ejp.active, TRUE) = TRUE AND ejp.CompanyId = @CompanyId
            LEFT JOIN tblsetupsdetail r ON ejp.roleid = r.sdlid AND r.CompanyId = @CompanyId
            WHERE dut.CompanyId = @CompanyId AND dut.DocumentId = @DocumentId AND dut.IsDeleted = FALSE
            ORDER BY dut.Id;",
            new { CompanyId = companyId, DocumentId = documentId });

        return rows.ToList();
    }

    // Document-scoped equivalent of DocumentRequestComponent.InsertDistributionsAsync -- targets
    // DocumentRoleDistributions/DocumentUserDistributions (keyed by DocumentId) instead of the
    // DocumentRequest* tables. These are the SAME tables CreateDocumentFromApprovedRequestAsync's
    // own "Promote Role/User Distribution" steps populate when a Request-driven document is
    // approved -- inserted directly here instead since a direct-create submission has no Request
    // to promote from. Always expands "Any role" (null RoleId) into every active role, since
    // there's no separate Draft stage here to defer that to -- mirrors every Request-side
    // caller's expandAnyRole:true at actual submission time.
    private async Task InsertDocumentDistributionsAsync(
        int companyId,
        int documentId,
        IEnumerable<DistributionListCreateDto>? roles,
        IEnumerable<UserDistributionInputDto>? users,
        string empCode,
        IDbTransaction transaction,
        bool staged = false)
    {
        // staged = the list a revision proposes, held apart until the revision is approved (see
        // StageRevisionDistributionsAsync). Same columns, same expansion rules -- only the tables differ.
        var roleTable = staged ? "DocumentRevisionRoleDistributions" : "DocumentRoleDistributions";
        var userTable = staged ? "DocumentRevisionUserDistributions" : "DocumentUserDistributions";

        if (roles?.Any() == true)
        {
            foreach (var d in roles)
            {
                var targetRoleIds = d.RoleId.HasValue
                    ? new List<int?> { d.RoleId }
                    // "Any role" = every role mapped to this row's cabinet (Role Cabinet Mapping).
                    : (await RoleCabinetMappingQueries.GetMappedActiveRoleIdsAsync(
                            _common, companyId, d.DivisionCode, d.DepartmentCode, d.SubDepartmentCode, d.BusinessDomainCode, transaction))
                        .Select(r => (int?)r).ToList();

                // "Any role" on a unit where nobody holds a role expands into nothing, and the row used to vanish without a
                // word -- the document then went for approval with no Distribution List at all. Say so instead.
                if (!d.RoleId.HasValue && targetRoleIds.Count == 0)
                    throw new CustomException(
                        "A Distribution List row has no role selected, and no active employee holds a role in the Division / Department / " +
                        "Sub-Department it covers, so it would reach nobody. Select a role or change the organisation unit.", 400);

                foreach (var roleId in targetRoleIds)
                {
                    await _common.ExecuteAsync($@"
                        INSERT INTO {roleTable}
                        (CompanyId, DocumentId, DivisionCode, DepartmentCode, SubDepartmentCode,
                         BusinessDomainCode, RoleId, DistributionType, CreatedBy)
                        VALUES
                        (@CompanyId, @DocumentId, @DivisionCode, @DepartmentCode, @SubDepartmentCode,
                         @BusinessDomainCode, @RoleId, @DistributionTypeId, @CreatedBy);",
                    new
                    {
                        CompanyId = companyId,
                        DocumentId = documentId,
                        d.DivisionCode,
                        d.DepartmentCode,
                        d.SubDepartmentCode,
                        d.BusinessDomainCode,
                        RoleId = roleId,
                        d.DistributionTypeId,
                        CreatedBy = empCode
                    }, transaction);
                }
            }
        }

        if (users?.Any() == true)
        {
            foreach (var u in users)
            {
                // RoleId/cabinet are carried through (UserDistributionInputDto already supplies
                // them) so the "Document Users" grid can be rebuilt when a document is reopened --
                // it groups rows by role, and a row with no RoleId is skipped entirely. The
                // Request-scoped table has always stored these; the Document-scoped one dropped
                // them, which is why reopened documents showed an empty Document Users grid.
                await _common.ExecuteAsync($@"
                    INSERT INTO {userTable}
                    (CompanyId, DocumentId, EmployeeCode, RoleId, DivisionCode, DepartmentCode,
                     SubDepartmentCode, BusinessDomainCode, CreatedBy)
                    VALUES
                    (@CompanyId, @DocumentId, @EmployeeCode, @RoleId, @DivisionCode, @DepartmentCode,
                     @SubDepartmentCode, @BusinessDomainCode, @CreatedBy);",
                new
                {
                    CompanyId = companyId,
                    DocumentId = documentId,
                    u.EmployeeCode,
                    u.RoleId,
                    u.DivisionCode,
                    u.DepartmentCode,
                    u.SubDepartmentCode,
                    u.BusinessDomainCode,
                    CreatedBy = empCode
                }, transaction);
            }
        }

        //-------------------------------------------------
        // Auto-expand roles into specific users -- mirrors InsertDistributionsAsync's own
        // role-to-employee expansion, minus the cabinet-scope/RoleId columns
        // DocumentUserDistributions doesn't have (unlike its DocumentRequestUserDistributions
        // counterpart).
        //-------------------------------------------------
        if (roles?.Any() == true)
        {
            // RoleId/cabinet are deliberately left NULL here -- mirrors the Request-side
            // expansion insert (DocumentRequestComponent). Those columns mean "which Document
            // Users grid row did the user pick this employee under", and an employee auto-expanded
            // from the Distribution List was never picked there. DRUsersComponent skips rows with
            // a null RoleId, which is exactly what keeps the expanded employees out of the
            // Document Users grid while the Distribution List card still shows the role rules.
            await _common.ExecuteAsync($@"
                INSERT INTO {userTable}
                (CompanyId, DocumentId, EmployeeCode, CreatedBy)
                SELECT DISTINCT
                    dr.CompanyId,
                    dr.DocumentId,
                    TRIM(e.empcode),
                    @CreatedBy
                FROM {roleTable} dr
                INNER JOIN tblEmployee e ON e.CompanyId = dr.CompanyId AND COALESCE(e.Active, 1) IN (1, 2) AND e.CompanyId = @CompanyId
                INNER JOIN TblEmpJobProfile ejp ON e.empid = ejp.empid AND COALESCE(ejp.Active, TRUE) = TRUE AND ejp.CompanyId = @CompanyId
                WHERE dr.DocumentId = @DocumentId
                  AND dr.CompanyId = @CompanyId
                  AND ejp.roleid = dr.RoleId
                  AND (COALESCE(dr.DivisionCode, '') = '' OR dr.DivisionCode = e.divid::text)
                  AND (COALESCE(dr.DepartmentCode, '') = '' OR dr.DepartmentCode = e.mdptid::text)
                  AND (COALESCE(dr.SubDepartmentCode, '') = '' OR dr.SubDepartmentCode = e.dptid::text)
                  AND 1 = 1
                  AND NOT EXISTS (
                      SELECT 1 FROM {userTable} u
                      WHERE u.DocumentId = dr.DocumentId
                        AND u.EmployeeCode = TRIM(e.empcode)
                  );",
            new
            {
                CompanyId = companyId,
                DocumentId = documentId,
                CreatedBy = empCode
            }, transaction);
        }
    }

    //-------------------------------------------------
    // A revision's Document Users / Distribution List, per version
    //-------------------------------------------------
    // DocumentRoleDistributions / DocumentUserDistributions hold the list of the version IN FORCE and are not versioned.
    // While a revision is waiting for approval, the list it proposes is kept apart (DocumentRevision*Distributions,
    // flagged by a row in DocumentRevisionDistributions), so:
    //   - the approver, and the person reworking the revision, see the proposed list;
    //   - everyone else, and every other feature (training, notifications, reports, obsoletion), keeps seeing the list of
    //     the version in force, untouched;
    //   - approval (the version becoming Effective) moves the proposed list onto the document, and rejection throws it away.

    // The list a screen should show for a document: the revision's proposed list while one is waiting, otherwise the
    // document's own. Same columns either way, spelled out so a column added to one table later cannot misalign the UNION.
    private const string RoleDistributionsToShow = @"(
        SELECT x.Id, x.CompanyId, x.DocumentId, x.DivisionCode, x.DepartmentCode, x.SubDepartmentCode, x.BusinessDomainCode,
               x.RoleId, x.DistributionType, x.CreatedAt, x.CreatedBy, x.IsRetrieved, x.RetrievedAt, x.RetrievedBy
        FROM DocumentRoleDistributions x
        WHERE NOT EXISTS (SELECT 1 FROM DocumentRevisionDistributions h WHERE h.CompanyId = x.CompanyId AND h.DocumentId = x.DocumentId)
        UNION ALL
        SELECT s.Id, s.CompanyId, s.DocumentId, s.DivisionCode, s.DepartmentCode, s.SubDepartmentCode, s.BusinessDomainCode,
               s.RoleId, s.DistributionType, s.CreatedAt, s.CreatedBy, s.IsRetrieved, s.RetrievedAt, s.RetrievedBy
        FROM DocumentRevisionRoleDistributions s)";

    private const string UserDistributionsToShow = @"(
        SELECT x.Id, x.CompanyId, x.DocumentId, x.EmployeeCode, x.CreatedAt, x.CreatedBy, x.RoleId,
               x.DivisionCode, x.DepartmentCode, x.SubDepartmentCode, x.BusinessDomainCode
        FROM DocumentUserDistributions x
        WHERE NOT EXISTS (SELECT 1 FROM DocumentRevisionDistributions h WHERE h.CompanyId = x.CompanyId AND h.DocumentId = x.DocumentId)
        UNION ALL
        SELECT s.Id, s.CompanyId, s.DocumentId, s.EmployeeCode, s.CreatedAt, s.CreatedBy, s.RoleId,
               s.DivisionCode, s.DepartmentCode, s.SubDepartmentCode, s.BusinessDomainCode
        FROM DocumentRevisionUserDistributions s)";

    // Throws away whatever list a revision of this document had waiting. Nothing else is touched.
    public async Task DiscardStagedRevisionDistributionsAsync(int companyId, int documentId, IDbTransaction transaction)
    {
        await _common.ExecuteAsync(@"
            DELETE FROM DocumentRevisionRoleDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;
            DELETE FROM DocumentRevisionUserDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;
            DELETE FROM DocumentRevisionDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;",
            new { DocumentId = documentId, CompanyId = companyId }, transaction);
    }

    // Starts a fresh, empty proposed list for the document (replacing any earlier one). The caller then fills it.
    public async Task BeginStagedRevisionDistributionsAsync(int companyId, int documentId, string empCode, IDbTransaction transaction)
    {
        await DiscardStagedRevisionDistributionsAsync(companyId, documentId, transaction);
        await _common.ExecuteAsync(@"
            INSERT INTO DocumentRevisionDistributions (CompanyId, DocumentId, CreatedBy)
            VALUES (@CompanyId, @DocumentId, @CreatedBy);",
            new { CompanyId = companyId, DocumentId = documentId, CreatedBy = empCode }, transaction);
    }

    // The list the person on the Revision screen submitted becomes the revision's proposed list. The document's own list,
    // which belongs to the version in force, is not touched.
    private async Task StageRevisionDistributionsAsync(
        int companyId,
        int documentId,
        IEnumerable<DistributionListCreateDto>? roles,
        IEnumerable<UserDistributionInputDto>? users,
        string empCode,
        IDbTransaction transaction)
    {
        await BeginStagedRevisionDistributionsAsync(companyId, documentId, empCode, transaction);
        await InsertDocumentDistributionsAsync(companyId, documentId, roles, users, empCode, transaction, staged: true);
    }

    // The revision became Effective: its proposed list now IS the document's list. No-op when the revision proposed none
    // (nothing was changed on the Revision screen), which leaves the document's list as it was.
    public async Task ApplyStagedRevisionDistributionsAsync(int companyId, int documentId, IDbTransaction transaction)
    {
        var hasStaged = await _common.ExecuteScalarAsync<bool>(@"
            SELECT EXISTS (SELECT 1 FROM DocumentRevisionDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId);",
            new { DocumentId = documentId, CompanyId = companyId }, transaction);
        if (!hasStaged)
            return;

        await _common.ExecuteAsync(@"
            DELETE FROM DocumentRoleDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;
            DELETE FROM DocumentUserDistributions WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId;

            INSERT INTO DocumentRoleDistributions
                (CompanyId, DocumentId, DivisionCode, DepartmentCode, SubDepartmentCode, BusinessDomainCode,
                 RoleId, DistributionType, CreatedAt, CreatedBy)
            SELECT CompanyId, DocumentId, DivisionCode, DepartmentCode, SubDepartmentCode, BusinessDomainCode,
                   RoleId, DistributionType, CreatedAt, CreatedBy
            FROM DocumentRevisionRoleDistributions
            WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId
            ORDER BY Id;

            INSERT INTO DocumentUserDistributions
                (CompanyId, DocumentId, EmployeeCode, CreatedAt, CreatedBy, RoleId,
                 DivisionCode, DepartmentCode, SubDepartmentCode, BusinessDomainCode)
            SELECT CompanyId, DocumentId, EmployeeCode, CreatedAt, CreatedBy, RoleId,
                   DivisionCode, DepartmentCode, SubDepartmentCode, BusinessDomainCode
            FROM DocumentRevisionUserDistributions
            WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId
            ORDER BY Id;",
            new { DocumentId = documentId, CompanyId = companyId }, transaction);

        await DiscardStagedRevisionDistributionsAsync(companyId, documentId, transaction);
    }

    // Resolves (creating if needed) a real, fully-populated WorkflowStepDefinitions row for an
    // ad-hoc, this-document-only approver -- WorkflowExecutionSteps.StepDefinitionId is NOT NULL
    // in the live schema (verified directly, no migration made), and several existing readers
    // (the Approval History modal's data source, the Word-merge signature block) LEFT JOIN
    // WorkflowStepDefinitions and display its StepType/role name, so a real row here means they
    // show "Ad-hoc Approver" correctly with zero changes needed in any of those consumers.
    //
    // The sentinel WorkflowPolicies/WorkflowPolicyVersions pair this hangs off is created once
    // (IsActive=FALSE, IsDeleted=TRUE, no cabinet/document-type scoping) and is invisible to every
    // policy-resolution query in the app (this method's own lookup above, CreateWorkflowStepsByFilterAsync,
    // the admin Workflow Policies list) since they all filter on IsActive/IsDeleted -- it can never
    // be resolved as a real policy for a future document, and never appears in any admin listing.
    // Mirrors the mechanics (not the intent) of WorkflowStepComponent.CreateWorkflowStepsByFilterAsync's
    // own lazy "System Generated" policy creation.
    //
    // A fresh WorkflowStepDefinitions row is inserted every call (never reused/looked-up) --
    // simplest correct option given this app's document volume makes the extra rows negligible,
    // and avoids any lookup/race complexity for what is, by definition, a one-off addition.
    /// <summary>
    /// The ad-hoc approver currently carried on this document, if any -- for the Draft/Reverted
    /// Documents tab to show in its Workflow Authorities preview.
    ///
    /// A rework does not discharge an ad-hoc approver (see SubmitDocumentAsync's own carry-over
    /// of this same query): they live only as a step on the execution that was sent back, and get
    /// re-added to the next one silently unless the caller names a replacement. That silence is
    /// exactly the gap being closed here -- the person resubmitting a reverted document could not
    /// see, before submitting, that an ad-hoc approver was still going to be asked.
    ///
    /// Every ad-hoc step hangs off the sentinel policy EnsureAdHocApproverStepDefinitionAsync
    /// creates, which nothing else uses, so this finds one and nothing else. Only the most recent
    /// execution's ad-hoc approver is returned -- the UI caps this at one entry.
    /// </summary>
    public async Task<AdHocApproverPreviewDto?> GetCarriedOverAdHocApproverAsync(int documentId)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int companyId = int.Parse(_CompanyId);

        // DocumentAdHocApprovers is the durable store (see PersistAdHocApproversAsync) -- checked
        // first so a plain Draft that was never submitted previews correctly too, not just a
        // reverted document that already has a real WorkflowExecutionSteps row.
        var persistedRow = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT daa.EmployeeCode,
                   LTRIM(RTRIM(COALESCE(e.firstname,'') || ' ' || COALESCE(e.midname,'') || ' ' || COALESCE(e.lastname,''))) AS EmployeeName
            FROM DocumentAdHocApprovers daa
            LEFT JOIN tblEmployee e ON TRIM(e.empCode) = TRIM(daa.EmployeeCode) AND e.CompanyId = @CompanyId
            WHERE daa.CompanyId = @CompanyId AND daa.DocumentId = @DocumentId AND daa.IsDeleted = FALSE
            ORDER BY daa.Id DESC
            LIMIT 1;",
            new { CompanyId = companyId, DocumentId = documentId });

        if (persistedRow != null)
        {
            var persistedCode = Convert.ToString(persistedRow.employeecode);
            if (!string.IsNullOrWhiteSpace(persistedCode))
            {
                var persistedName = Convert.ToString(persistedRow.employeename);
                // The person's actual job Role in the company (e.g. "Manager", "Director") --
                // same lookup, same tables, the picker on Create/Update Document itself uses
                // (PeoplePartnersComponent.GetEmployeeRoleByCodeAsync) -- not the workflow-step
                // "Review" placeholder EnsureAdHocApproverStepDefinitionAsync's StepType carries,
                // which is a different, deliberately generic value for a different purpose.
                var persistedRole = await _peoplePartnersComponent.GetEmployeeRoleByCodeAsync(persistedCode);
                return new AdHocApproverPreviewDto
                {
                    EmployeeCode = persistedCode,
                    EmployeeName = string.IsNullOrWhiteSpace(persistedName) ? persistedCode : persistedName,
                    Role = string.IsNullOrWhiteSpace(persistedRole) ? "Review" : persistedRole,
                };
            }
        }

        // Falls back to the previous execution's own WorkflowExecutionSteps row -- only reached
        // for documents reverted before DocumentAdHocApprovers existed.
        var row = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT wes.AssignedUserId AS EmployeeCode,
                   LTRIM(RTRIM(COALESCE(e.firstname,'') || ' ' || COALESCE(e.midname,'') || ' ' || COALESCE(e.lastname,''))) AS EmployeeName
            FROM WorkflowExecutionSteps wes
            JOIN WorkflowExecutions we ON we.Id = wes.WorkflowExecutionId AND we.CompanyId = wes.CompanyId
            JOIN WorkflowStepDefinitions wsd ON wsd.Id = wes.StepDefinitionId
            JOIN WorkflowPolicyVersions wpv ON wpv.Id = wsd.WorkflowPolicyVersionId
            JOIN WorkflowPolicies wp ON wp.Id = wpv.WorkflowPolicyId
            LEFT JOIN tblEmployee e ON TRIM(e.empCode) = TRIM(wes.AssignedUserId) AND e.CompanyId = @CompanyId
            WHERE we.CompanyId = @CompanyId
              AND we.EntityType = 'Document'
              AND we.EntityId = @DocumentId
              AND wp.Name = 'System Generated - Ad-hoc Approvers'
              AND wes.AssignedUserId IS NOT NULL
            ORDER BY we.Id DESC, wes.Id DESC
            LIMIT 1;",
            new { CompanyId = companyId, DocumentId = documentId });

        if (row == null)
            return null;

        var employeeCode = Convert.ToString(row.employeecode);
        if (string.IsNullOrWhiteSpace(employeeCode))
            return null;

        var name = Convert.ToString(row.employeename);

        // Same actual-job-Role lookup as the persisted-table branch above -- wsd.StepType (the
        // "role" this row was originally selected on) is always the workflow-step placeholder
        // "Review" (see EnsureAdHocApproverStepDefinitionAsync), never the person's real Role, so
        // it was never the right value to show here in the first place.
        var role = await _peoplePartnersComponent.GetEmployeeRoleByCodeAsync(employeeCode);

        return new AdHocApproverPreviewDto
        {
            EmployeeCode = employeeCode,
            // Falls back to the code itself if the employee record can't be resolved, rather than
            // showing a blank name for a real, already-approved step.
            EmployeeName = string.IsNullOrWhiteSpace(name) ? employeeCode : name,
            Role = string.IsNullOrWhiteSpace(role) ? "Review" : role,
        };
    }

    private static string ZeroTrimmed(string? code) => (code ?? string.Empty).Trim().TrimStart('0');

    /// <summary>
    /// What the approval dialog needs to offer "add an ad-hoc approver": whether the caller may, and the
    /// remaining sequence (their own step first) so they can choose a position.
    ///
    /// May only when the workflow is currently WITH them and their step in the policy carries "Can add
    /// ad-hoc approver". The step is read from the running workflow's own snapshot, not the policy, so a
    /// policy edited while the document is in flight does not change what this person was given.
    /// </summary>
    /// <summary>
    /// The signing authorities of a DOCUMENT, for screens that only know the document (Create or Update Document, Post-Training, the reports):
    /// the chain of the workflow run that is still going on, or -- when none is -- of the most recent one, in the same shape as
    /// GetAdHocOptionsAsync. A document with no workflow at all (uploaded straight in as Effective) has an empty chain.
    /// </summary>
    public async Task<AdHocOptionsDto> GetSigningAuthoritiesByDocumentAsync(int documentId)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int companyId = int.Parse(_CompanyId);

        var executionId = await _common.ExecuteScalarAsync<int?>(@"
            SELECT we.Id FROM WorkflowExecutions we
            WHERE we.CompanyId = @CompanyId AND we.EntityType = 'Document' AND we.EntityId = @DocumentId
            ORDER BY (we.Status = 'Running') DESC, we.Id DESC
            LIMIT 1;", new { CompanyId = companyId, DocumentId = documentId });

        return executionId.HasValue ? await GetAdHocOptionsAsync(executionId.Value) : new AdHocOptionsDto();
    }

    public async Task<AdHocOptionsDto> GetAdHocOptionsAsync(int executionId)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int companyId = int.Parse(_CompanyId);
        var clientIp = _clientContextService.GetClientIP();
        var empCode = _utilities.GetEmpCodeForHCMS(_utilities.GetEmpid(clientIp).ToString());

        var result = new AdHocOptionsDto();

        var steps = (await _common.QueryAsync<dynamic>(@"
            SELECT wes.Id, wes.StepOrder, wes.IsActive, wes.IsAdHoc, wes.AssignedUserId, wes.CanAddAdHocApprover,
                   wes.Decision, emp.FullName, emp.Designation,
                   -- When the step reached its approver: the workflow start for the first step, otherwise when the step before it was decided
                   -- (the same rule the Approval History used). A step that has not been reached yet has none.
                   COALESCE(
                       LAG(wes.ActionAt) OVER (PARTITION BY wes.WorkflowExecutionId ORDER BY wes.StepOrder, wes.Id),
                       CASE WHEN ROW_NUMBER() OVER (PARTITION BY wes.WorkflowExecutionId ORDER BY wes.StepOrder, wes.Id) = 1
                            THEN we.StartedAt END
                   ) AS ReceivedOn,
                   wes.ActionAt AS StatusUpdatedOn
            FROM WorkflowExecutionSteps wes
            JOIN WorkflowExecutions we ON we.CompanyId = wes.CompanyId AND we.Id = wes.WorkflowExecutionId
            LEFT JOIN LATERAL (
                SELECT LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' || COALESCE(e.midname, '') || ' ' || COALESCE(e.lastname, ''))) AS FullName,
                       COALESCE((SELECT d.name FROM public.tblempjobprofile j
                          JOIN public.tblsetupsdetail d ON d.sdlid = j.dsgid
                         WHERE j.empid = e.empid AND COALESCE(j.Active, TRUE) = TRUE
                         ORDER BY (j.CompanyId = @CompanyId) DESC, j.jobprofileid DESC LIMIT 1),
                       (SELECT d2.name FROM public.tblsetupsdetail d2 WHERE d2.sdlid = e.dsgid)) AS Designation
                FROM tblEmployee e
                WHERE LTRIM(RTRIM(e.empcode::text), '0') = LTRIM(RTRIM(wes.AssignedUserId::text), '0')
                ORDER BY (e.CompanyId = @CompanyId) DESC, e.empid DESC
                LIMIT 1
            ) emp ON TRUE
            WHERE wes.CompanyId = @CompanyId AND wes.WorkflowExecutionId = @ExecutionId
            ORDER BY wes.StepOrder, wes.Id;",
            new { CompanyId = companyId, ExecutionId = executionId })).ToList();

        // The whole chain is returned (decided steps included) so the approver sees where they sit in it.
        // Only the step that is currently active -- the caller's own, when they may add one -- and the
        // undecided ones after it are valid places to insert; AddAdHocApproversAsync enforces that.
        // A workflow that has finished (approved, rejected, reverted) has no active step: the chain is still returned, as the record of who
        // signed and when, but nobody can add to it. (This used to return nothing, so the modal was empty for a completed workflow.)
        var current = steps.FirstOrDefault(x => x.isactive == true);
        if (current != null)
        {
            result.CurrentStepId = (long)Convert.ToInt64(current.id);
            result.CanAddAdHocApprover =
                current.canaddadhocapprover == true && ZeroTrimmed(Convert.ToString(current.assigneduserid)) == ZeroTrimmed(empCode)
                && ZeroTrimmed(empCode).Length > 0;
        }

        foreach (var st in steps)
        {
            result.Steps.Add(new AdHocSequenceStepDto
            {
                StepId = Convert.ToInt64(st.id),
                StepOrder = Convert.ToInt32(st.steporder),
                EmployeeCode = (Convert.ToString(st.assigneduserid) ?? string.Empty).Trim(),
                EmployeeName = Convert.ToString(st.fullname) ?? string.Empty,
                Designation = Convert.ToString(st.designation) ?? string.Empty,
                IsCurrent = st.isactive == true,
                IsAdHoc = st.isadhoc == true,
                Decision = (Convert.ToString(st.decision) ?? string.Empty).Trim(),
                IsDecided = !string.IsNullOrWhiteSpace(Convert.ToString(st.decision)),
                ReceivedOn = st.receivedon is DateTime received ? received : (DateTime?)null,
                StatusUpdatedOn = st.statusupdatedon is DateTime updated ? updated : (DateTime?)null,
            });
        }

        return result;
    }

    /// <summary>
    /// Designation of one employee (same lookup the approval chain uses), so a newly picked ad-hoc approver
    /// is listed with a designation like everyone else. Empty when none is on file.
    /// </summary>
    public async Task<string> GetAdHocApproverDesignationAsync(string? empCode)
    {
        if (string.IsNullOrWhiteSpace(empCode) || ZeroTrimmed(empCode).Length == 0)
            return string.Empty;

        int companyId = int.Parse(_utilities.GetCompanyId(_clientContextService.GetClientIP()));
        var rows = await _common.QueryAsync<string>(@"
            SELECT COALESCE((SELECT d.name FROM public.tblempjobprofile j
                      JOIN public.tblsetupsdetail d ON d.sdlid = j.dsgid
                     WHERE j.empid = e.empid AND COALESCE(j.Active, TRUE) = TRUE
                     ORDER BY (j.CompanyId = @CompanyId) DESC, j.jobprofileid DESC LIMIT 1),
                       (SELECT d2.name FROM public.tblsetupsdetail d2 WHERE d2.sdlid = e.dsgid)) AS Designation
            FROM tblEmployee e
            WHERE LTRIM(RTRIM(e.empcode::text), '0') = LTRIM(RTRIM(@EmpCode), '0')
            ORDER BY (e.CompanyId = @CompanyId) DESC, e.empid DESC
            LIMIT 1;",
            new { CompanyId = companyId, EmpCode = empCode });

        return (rows.FirstOrDefault() ?? string.Empty).Trim();
    }

    /// <summary>
    /// Of the given workflow runs, the ones the caller may add an ad-hoc approver to right now -- the same
    /// rule GetAdHocOptionsAsync / AddAdHocApproversAsync enforce (the workflow is currently with the caller,
    /// and their step carries "Can add ad-hoc approver"), asked for many runs in one query so the approvals
    /// grid can show an "Ad-hoc Approver" link only on the rows where it applies.
    /// </summary>
    public async Task<List<int>> GetAdHocAuthorityAsync(List<int>? executionIds)
    {
        if (executionIds == null || executionIds.Count == 0)
            return new List<int>();

        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int companyId = int.Parse(_CompanyId);
        var empCode = _utilities.GetEmpCodeForHCMS(_utilities.GetEmpid(_clientContextService.GetClientIP()).ToString());
        if (ZeroTrimmed(empCode).Length == 0)
            return new List<int>();

        var rows = await _common.QueryAsync<int>(@"
            SELECT DISTINCT wes.WorkflowExecutionId
            FROM WorkflowExecutionSteps wes
            WHERE wes.CompanyId = @CompanyId
              AND wes.WorkflowExecutionId = ANY(@ExecutionIds)
              AND wes.IsActive = TRUE
              AND wes.Decision IS NULL
              AND wes.CanAddAdHocApprover = TRUE
              AND LTRIM(RTRIM(wes.AssignedUserId::text), '0') = LTRIM(RTRIM(@EmpCode), '0');",
            new { CompanyId = companyId, ExecutionIds = executionIds.ToArray(), EmpCode = empCode });

        return rows.ToList();
    }

    /// <summary>
    /// Adds the ad-hoc approvers the person approving has chosen, each at the position they chose.
    ///
    /// Rules, all enforced here -- the screen is a convenience, not the control:
    ///  * the workflow must currently be with the caller, and their step must carry "Can add ad-hoc approver";
    ///  * a position is "immediately after step X", where X is their own step or a later step that has not
    ///    been decided yet, or null for the very end -- decided steps are never moved or jumped;
    ///  * the same person cannot be added twice, nor someone already in this workflow's sequence.
    /// Steps that follow the new one move down by one, so StepOrder stays a plain 1..N sequence.
    /// </summary>
    private async Task AddAdHocApproversAsync(
        int companyId, string empCode, int documentId, int executionId, dynamic currentStep,
        List<AdHocPlacementDto> requested, IDbTransaction transaction)
    {
        if (!(currentStep.canaddadhocapprover == true))
            throw new CustomException("Your step in this approval workflow is not set up to add an ad-hoc approver.", 400);

        if (ZeroTrimmed(Convert.ToString(currentStep.assigneduserid)) != ZeroTrimmed(empCode) || ZeroTrimmed(empCode).Length == 0)
            throw new CustomException("Only the approver this document is currently with can add an ad-hoc approver.", 400);

        long currentStepId = Convert.ToInt64(currentStep.id);
        int currentOrder = Convert.ToInt32(currentStep.steporder);

        var seen = new HashSet<string>();
        var placedAt = new Dictionary<long, int>();   // anchor step id (-1 = end) -> how many already put there
        var summary = new List<object>();

        foreach (var req in requested)
        {
            string code = (req.EmployeeCode ?? string.Empty).Trim();
            if (code.Length == 0)
                throw new CustomException("Select the ad-hoc approver to add.", 400);

            if (!seen.Add(ZeroTrimmed(code)))
                throw new CustomException("The same ad-hoc approver was selected more than once.", 400);

            var person = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' || COALESCE(e.midname, '') || ' ' || COALESCE(e.lastname, ''))) AS FullName
                FROM tblEmployee e
                INNER JOIN tblempjobprofile ejp ON e.empid = ejp.empid
                WHERE e.CompanyId = @CompanyId AND TRIM(e.empcode) = @EmployeeCode
                  AND COALESCE(e.Active, 1) IN (1, 2) AND COALESCE(ejp.Active, TRUE) = TRUE
                LIMIT 1;",
                new { CompanyId = companyId, EmployeeCode = code }, transaction);

            if (person == null)
                throw new CustomException($"Selected ad-hoc approver ({code}) was not found or is not active.", 404);

            string name = Convert.ToString(person.fullname) ?? code;

            var alreadyIn = await _common.ExecuteScalarAsync<int>(@"
                SELECT COUNT(1) FROM WorkflowExecutionSteps
                WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId
                  AND LTRIM(RTRIM(AssignedUserId), '0') = LTRIM(RTRIM(@Code), '0');",
                new { CompanyId = companyId, ExecutionId = executionId, Code = code }, transaction);

            if (alreadyIn > 0)
                throw new CustomException($"{name} is already part of this approval workflow.", 400);

            // Where the new step goes.
            long anchorKey;
            int anchorOrder;
            if (req.InsertAfterStepId == null)
            {
                anchorKey = -1;
                anchorOrder = await _common.ExecuteScalarAsync<int>(@"
                    SELECT COALESCE(MAX(StepOrder), 0) FROM WorkflowExecutionSteps
                    WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId;",
                    new { CompanyId = companyId, ExecutionId = executionId }, transaction);
            }
            else
            {
                anchorKey = req.InsertAfterStepId.Value;
                var anchor = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                    SELECT Id, StepOrder, Decision FROM WorkflowExecutionSteps
                    WHERE Id = @StepId AND CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId;",
                    new { StepId = anchorKey, CompanyId = companyId, ExecutionId = executionId }, transaction);

                if (anchor == null)
                    throw new CustomException("The position chosen is not part of this workflow any more. Please reopen and try again.", 400);

                bool isCurrent = Convert.ToInt64(anchor.id) == currentStepId;
                if (!isCurrent && (Convert.ToInt32(anchor.steporder) < currentOrder || anchor.decision != null))
                    throw new CustomException("An ad-hoc approver cannot be placed before a step that has already been decided.", 400);

                anchorOrder = Convert.ToInt32(anchor.steporder);
            }

            // Several approvers sharing one anchor keep the order they were listed in.
            placedAt.TryGetValue(anchorKey, out int alreadyAtAnchor);
            int newOrder = anchorKey == -1 ? anchorOrder + 1 : anchorOrder + alreadyAtAnchor + 1;
            placedAt[anchorKey] = alreadyAtAnchor + 1;

            await _common.ExecuteAsync(@"
                UPDATE WorkflowExecutionSteps SET StepOrder = StepOrder + 1
                WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId AND StepOrder >= @NewOrder;",
                new { CompanyId = companyId, ExecutionId = executionId, NewOrder = newOrder }, transaction);

            string actualUserId = code;
            var transferTo = await _common.ExecuteScalarAsync<string>(@"
                SELECT EmployeeTo FROM ResponsibilityTransfers
                WHERE EmployeeFrom = @EmpFrom AND CompanyId = @CompanyId AND Status = 2
                  AND EffectiveDateFrom <= CURRENT_DATE
                  AND (EffectiveDateTo IS NULL OR EffectiveDateTo >= CURRENT_DATE)
                ORDER BY Id DESC LIMIT 1;",
                new { EmpFrom = actualUserId, CompanyId = companyId }, transaction);
            if (!string.IsNullOrEmpty(transferTo)) actualUserId = transferTo;

            var stepDefId = await EnsureAdHocApproverStepDefinitionAsync(companyId, empCode, actualUserId, transaction);

            await _common.ExecuteAsync(@"
                INSERT INTO WorkflowExecutionSteps
                    (CompanyId, WorkflowExecutionId, StepDefinitionId, AssignedUserId, AssignedRoleId, AssignedDesignationId,
                     StepOrder, Observation, IsActive, IsAdHoc, AddedBy, CanAddAdHocApprover)
                VALUES
                    (@CompanyId, @ExecutionId, @StepDefId, @UserId, NULL, NULL, @StepOrder, '', FALSE, TRUE, @AddedBy, FALSE);",
                new { CompanyId = companyId, ExecutionId = executionId, StepDefId = stepDefId, UserId = actualUserId, StepOrder = newOrder, AddedBy = empCode },
                transaction);

            summary.Add(new { EmployeeCode = actualUserId, Name = name, AtStepOrder = newOrder });
        }

        await _auditLogComponent.LogActionAsync(companyId, empCode, "Ad-hoc Approver Added", "Document",
            documentId, _clientContextService.GetRequestIpAddress(),
            newValues: System.Text.Json.JsonSerializer.Serialize(new { ExecutionId = executionId, Added = summary }),
            transaction: transaction);
    }

    /// <summary>
    /// Puts back the ad-hoc approver(s) of the run this document was last sent back from.
    ///
    /// Ad-hoc approvers are steps of one workflow run. A revert ends that run and resubmitting starts a new one built from the
    /// policy alone, so the ad-hoc approver silently dropped out -- whoever sent the document back (the ad-hoc approver included).
    /// Only a run that ended as Reworked carries over: after an approval or a rejection the next submission is a fresh round
    /// and must not inherit anyone.
    ///
    /// Each one goes right after the policy step it followed before (matched on the step definition and approver, then on the
    /// definition alone, then on the approver); if that step is no longer in the workflow it goes at the end. Someone who is now
    /// a policy approver anyway, or who has left the company, is skipped. The steps after it move down by one, as in
    /// AddAdHocApproversAsync, so StepOrder stays a plain 1..N sequence.
    /// </summary>
    private async Task CarryOverAdHocApproversAsync(int companyId, string empCode, int documentId, long executionId, IDbTransaction transaction)
    {
        var previous = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT Id, Status FROM WorkflowExecutions
            WHERE CompanyId = @CompanyId AND EntityType = 'Document' AND EntityId = @DocumentId AND Id < @ExecutionId
            ORDER BY Id DESC LIMIT 1;",
            new { CompanyId = companyId, DocumentId = documentId, ExecutionId = executionId }, transaction);

        if (previous == null || !string.Equals(Convert.ToString(previous.status), "Reworked", StringComparison.OrdinalIgnoreCase))
            return;

        var oldSteps = (await _common.QueryAsync<dynamic>(@"
            SELECT StepOrder, StepDefinitionId, AssignedUserId, IsAdHoc, AddedBy
            FROM WorkflowExecutionSteps
            WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @PreviousId
            ORDER BY StepOrder;",
            new { CompanyId = companyId, PreviousId = (long)previous.id }, transaction)).ToList();

        if (!oldSteps.Any(s => s.isadhoc == true))
            return;

        long? anchorDef = null;
        string? anchorUser = null;
        var placedAfter = new Dictionary<string, int>();   // which policy step they follow -> how many are already there

        foreach (var step in oldSteps)
        {
            if (step.isadhoc != true)
            {
                anchorDef = Convert.ToInt64(step.stepdefinitionid);
                anchorUser = Convert.ToString(step.assigneduserid);
                continue;
            }

            string code = (Convert.ToString(step.assigneduserid) ?? string.Empty).Trim();
            if (code.Length == 0) continue;

            if (await EmployeeStatusHelper.IsSeparatedAsync(_common, companyId, code, transaction)) continue;

            var alreadyIn = await _common.ExecuteScalarAsync<int>(@"
                SELECT COUNT(1) FROM WorkflowExecutionSteps
                WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId
                  AND LTRIM(RTRIM(AssignedUserId), '0') = LTRIM(RTRIM(@Code), '0');",
                new { CompanyId = companyId, ExecutionId = executionId, Code = code }, transaction);
            if (alreadyIn > 0) continue;

            // The policy step this one followed, found again in the new run.
            int? anchorOrder = null;
            if (anchorDef != null)
            {
                anchorOrder = await _common.ExecuteScalarAsync<int?>(@"
                    SELECT StepOrder FROM WorkflowExecutionSteps
                    WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId AND COALESCE(IsAdHoc, FALSE) = FALSE
                      AND StepDefinitionId = @DefId AND LTRIM(RTRIM(AssignedUserId), '0') = LTRIM(RTRIM(@User), '0')
                    ORDER BY StepOrder LIMIT 1;",
                    new { CompanyId = companyId, ExecutionId = executionId, DefId = anchorDef, User = anchorUser ?? string.Empty }, transaction);

                anchorOrder ??= await _common.ExecuteScalarAsync<int?>(@"
                    SELECT StepOrder FROM WorkflowExecutionSteps
                    WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId AND COALESCE(IsAdHoc, FALSE) = FALSE
                      AND StepDefinitionId = @DefId
                    ORDER BY StepOrder LIMIT 1;",
                    new { CompanyId = companyId, ExecutionId = executionId, DefId = anchorDef }, transaction);

                anchorOrder ??= await _common.ExecuteScalarAsync<int?>(@"
                    SELECT StepOrder FROM WorkflowExecutionSteps
                    WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId AND COALESCE(IsAdHoc, FALSE) = FALSE
                      AND LTRIM(RTRIM(AssignedUserId), '0') = LTRIM(RTRIM(@User), '0')
                    ORDER BY StepOrder LIMIT 1;",
                    new { CompanyId = companyId, ExecutionId = executionId, User = anchorUser ?? string.Empty }, transaction);
            }

            int newOrder;
            string key = anchorOrder?.ToString() ?? "end";
            placedAfter.TryGetValue(key, out int alreadyThere);
            if (anchorOrder == null)
            {
                int max = await _common.ExecuteScalarAsync<int>(@"
                    SELECT COALESCE(MAX(StepOrder), 0) FROM WorkflowExecutionSteps
                    WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId;",
                    new { CompanyId = companyId, ExecutionId = executionId }, transaction);
                newOrder = max + 1;
            }
            else
            {
                // Earlier carried-over ones already moved the policy step's followers down, so the anchor itself may have shifted;
                // counting how many are already placed after it keeps them in their original order.
                newOrder = anchorOrder.Value + alreadyThere + 1;
            }
            placedAfter[key] = alreadyThere + 1;

            await _common.ExecuteAsync(@"
                UPDATE WorkflowExecutionSteps SET StepOrder = StepOrder + 1
                WHERE CompanyId = @CompanyId AND WorkflowExecutionId = @ExecutionId AND StepOrder >= @NewOrder;",
                new { CompanyId = companyId, ExecutionId = executionId, NewOrder = newOrder }, transaction);

            var stepDefId = await EnsureAdHocApproverStepDefinitionAsync(companyId, empCode, code, transaction);
            string addedBy = Convert.ToString(step.addedby) ?? empCode;

            await _common.ExecuteAsync(@"
                INSERT INTO WorkflowExecutionSteps
                    (CompanyId, WorkflowExecutionId, StepDefinitionId, AssignedUserId, AssignedRoleId, AssignedDesignationId,
                     StepOrder, Observation, IsActive, IsAdHoc, AddedBy, CanAddAdHocApprover)
                VALUES
                    (@CompanyId, @ExecutionId, @StepDefId, @UserId, NULL, NULL, @StepOrder, '', FALSE, TRUE, @AddedBy, FALSE);",
                new { CompanyId = companyId, ExecutionId = executionId, StepDefId = stepDefId, UserId = code, StepOrder = newOrder, AddedBy = addedBy },
                transaction);
        }

        await _auditLogComponent.LogActionAsync(companyId, empCode, "Ad-hoc Approver Carried Over", "Document",
            documentId, _clientContextService.GetRequestIpAddress(),
            newValues: System.Text.Json.JsonSerializer.Serialize(new { ExecutionId = executionId, PreviousExecutionId = (long)previous.id }),
            transaction: transaction);
    }

    private async Task<int> EnsureAdHocApproverStepDefinitionAsync(int companyId, string empCode, string employeeCode, IDbTransaction transaction)
    {
        const string sentinelPolicyName = "System Generated - Ad-hoc Approvers";

        var policyId = await _common.ExecuteScalarAsync<int?>(@"
            SELECT Id FROM WorkflowPolicies
            WHERE CompanyId = @CompanyId AND EntityType = 'Document' AND Name = @PolicyName
            LIMIT 1;",
            new { CompanyId = companyId, PolicyName = sentinelPolicyName }, transaction);

        if (policyId == null)
        {
            policyId = await _common.ExecuteScalarAsync<int>(@"
                INSERT INTO WorkflowPolicies
                (
                    CompanyId, Name, EntityType, DivisionCode, DepartmentCode, SubDepartmentCode, BusinessDomainCode,
                    DocumentTypeCode, IsActive, IsDeleted, CreatedAt, CreatedBy, LastModifiedAt, LastModifiedBy
                )
                VALUES
                (
                    @CompanyId, @PolicyName, 'Document', NULL, NULL, NULL, NULL,
                    NULL, FALSE, TRUE, NOW(), @CreatedBy, NOW(), @CreatedBy
                )
                RETURNING Id;",
                new { CompanyId = companyId, PolicyName = sentinelPolicyName, CreatedBy = empCode }, transaction);
        }

        var versionId = await _common.ExecuteScalarAsync<int?>(@"
            SELECT Id FROM WorkflowPolicyVersions
            WHERE CompanyId = @CompanyId AND WorkflowPolicyId = @PolicyId
            LIMIT 1;",
            new { CompanyId = companyId, PolicyId = policyId }, transaction);

        if (versionId == null)
        {
            versionId = await _common.ExecuteScalarAsync<int>(@"
                INSERT INTO WorkflowPolicyVersions
                (
                    CompanyId, WorkflowPolicyId, VersionNumber, IsActive, CreatedAt, CreatedBy
                )
                VALUES
                (
                    @CompanyId, @PolicyId, 1, FALSE, NOW(), @CreatedBy
                )
                RETURNING Id;",
                new { CompanyId = companyId, PolicyId = policyId, CreatedBy = empCode }, transaction);
        }

        // StepType is what every consumer (Workflow Authorities preview, Approval History modal,
        // the Word-merge signature block) displays as this row's "Role" -- and in all three that
        // column means the person's role IN THE APPROVAL WORKFLOW, the same vocabulary a
        // policy-defined step uses ("Review", "Approve", ...), not their job title. An ad-hoc
        // approver is added to review the document, so "Review" is what belongs there.
        //
        // This deliberately does NOT use the employee's job Role: their job title is already
        // carried by the Designation column right next to it, so putting it in Role as well
        // produced rows reading Role "Director of the Board" / Designation "Director" -- the same
        // fact twice, and neither of them the workflow role the column is meant to show.
        const string adHocStepType = "Review";

        var stepDefId = await _common.ExecuteScalarAsync<int>(@"
            INSERT INTO WorkflowStepDefinitions
            (
                CompanyId, WorkflowPolicyVersionId, StepOrder, StepGroup, StepType, RoleId, DesignationId, UserId,
                RequiresAllApprovals, IsActive, IsDeleted, CreatedAt, CreatedBy, LastModifiedAt, LastModifiedBy
            )
            VALUES
            (
                @CompanyId, @VersionId, 1, 1, @StepType, NULL, NULL, @EmployeeCode,
                TRUE, FALSE, TRUE, NOW(), @CreatedBy, NOW(), @CreatedBy
            )
            RETURNING Id;",
            new
            {
                CompanyId = companyId,
                VersionId = versionId,
                StepType = adHocStepType,
                EmployeeCode = employeeCode,
                CreatedBy = empCode
            }, transaction);

        return stepDefId;
    }

    // A Document created from an approved Request may not have had its template attached yet
    // (the Request Creation form allows submitting without one). This lets it be attached here,
    // at Document Creation/Submission time, instead. A file and typed/existing content are
    // treated as interchangeable ways to satisfy this -- see the comment further below for why
    // this no longer branches on the DocumentType's configured TemplateType.
    // enforceRequired=false is used by SaveDocumentAsDraftAsync -- a Draft save must not reject
    // a document that simply doesn't have content yet (that's the whole point of a Draft); a real
    // Submit still requires it via the default true.
    private async Task AttachOrUpdateTemplateAsync(SubmitDocument input, dynamic doc, int companyId, string empCode, IDbTransaction transaction, bool enforceRequired = true)
    {
        bool hasFile = !string.IsNullOrWhiteSpace((string)doc.documenturl);
        bool hasContent = await _common.ExecuteScalarAsync<bool>(@"
            SELECT EXISTS(
                SELECT 1 FROM DocumentVersions
                WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND VersionType = 1
                  AND Content IS NOT NULL AND Content <> ''
            );", new { input.DocumentId, CompanyId = companyId }, transaction);

        bool fileProvided = input.DocumentFile != null && input.DocumentFile.Length > 0;
        bool contentProvided = !string.IsNullOrWhiteSpace(input.ProposedContent);

        // A file and typed/existing content are both acceptable ways to satisfy this,
        // regardless of the DocumentType's configured TemplateType (templateType above is no
        // longer used to force one or the other) -- the Create/Update form always shows both a
        // "Document File" upload AND a "type the content manually below" editor side by side,
        // so a document that already has real content (or gets it typed in now) must not be
        // blocked just because no separate file was attached, even when the configured template
        // is file-based (PDF/Word). Previously TemplateType 1/2 only ever checked for a file and
        // never looked at content at all, which is what was rejecting exactly that case.
        if (fileProvided)
        {
            // A new file at Document Creation time overwrites whatever was set at Request time.
            var uploadsRoot = DmsPaths.WebRootCombine("uploads", "documents");
            if (!Directory.Exists(uploadsRoot))
                Directory.CreateDirectory(uploadsRoot);

            var fileName = SanitizeDuplicatedExtension(input.DocumentFile!.FileName);
            var filePath = Path.Combine(uploadsRoot, fileName);

            using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await input.DocumentFile.CopyToAsync(stream);
            }

            var documentUrl = $"/uploads/documents/{fileName}";

            await _common.ExecuteAsync(@"
                UPDATE Documents
                SET DocumentURL = @DocumentUrl, LastModifiedAt = NOW(), LastModifiedBy = @UserId
                WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
                new { DocumentUrl = documentUrl, UserId = empCode, input.DocumentId, CompanyId = companyId }, transaction);

            // Also on the pending (VersionType 1) DocumentVersions row itself -- Documents.DocumentURL
            // above is a single, shared pointer that this same statement overwrites on every
            // submit, approved or not, so "the authorized document" (View Approved Documents, the
            // Request form's download, the Revision/Obsoletion picker) can never safely read it
            // once a document has been through more than one revision. Vw_Documents.documenturl
            // now prefers this per-version column (Effective over Draft) over the legacy
            // Documents.DocumentURL above, which stays only as a fallback for rows from before
            // this column was populated.
            await _common.ExecuteAsync(@"
                UPDATE DocumentVersions
                SET DocumentURL = @DocumentUrl, LastModifiedAt = NOW(), LastModifiedBy = @UserId
                WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND VersionType = 1;",
                new { DocumentUrl = documentUrl, UserId = empCode, input.DocumentId, CompanyId = companyId }, transaction);
        }

        if (contentProvided)
        {
            // New content at Document Creation time overwrites whatever was set at Request time.
            await _common.ExecuteAsync(@"
                UPDATE DocumentVersions
                SET Content = @Content, LastModifiedAt = NOW(), LastModifiedBy = @UserId
                WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND VersionType = 1;",
                new { Content = input.ProposedContent, UserId = empCode, input.DocumentId, CompanyId = companyId }, transaction);
        }

        // Nothing new provided now, and the document doesn't already have a file or content
        // from Request Creation time either -- genuinely nothing to submit.
        if (enforceRequired && !fileProvided && !contentProvided && !hasFile && !hasContent)
        {
            throw new CustomException("A document file or content is required before this document can be submitted.", 400);
        }
    }

    // Relocated here from DocumentRequestComponent (which still calls this via its injected
    // _documentComponent) so DocumentComponent's own direct-create path (see
    // CreateBareDocumentForSubmissionAsync) can call it too without a circular DI reference
    // (DocumentRequestComponent already depends on DocumentComponent, not the reverse).
    public async Task<string> GenerateDocumentNumberAsync(int companyId, string divisionCode, string departmentCode, string subDepartmentCode, string documentTypeCode, int? parentDocumentId, string businessDomainCode = null, IDbTransaction transaction = null)
    {
        // 1. Lookup Document Type Name to use as TYP
        var docTypeName = await _common.ExecuteScalarAsync<string>(@"
            SELECT Name FROM documenttypes
            WHERE Code = @DocumentTypeCode AND CompanyId = @CompanyId AND IsActive = TRUE AND IsDeleted = FALSE LIMIT 1",
            new { DocumentTypeCode = documentTypeCode, CompanyId = companyId }, transaction);

        if (string.IsNullOrWhiteSpace(docTypeName))
            docTypeName = "DOC"; // fallback

        // 2. Lookup Names for Cabinet Hierarchy
        var cabinetNames = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT
                (SELECT Name FROM divisions WHERE Code = @DivisionCode AND CompanyId = @CompanyId AND IsActive = TRUE AND IsDeleted = FALSE LIMIT 1) AS DivisionName,
                (SELECT Name FROM departments WHERE Code = @DepartmentCode AND CompanyId = @CompanyId AND IsActive = TRUE AND IsDeleted = FALSE LIMIT 1) AS DepartmentName,
                (SELECT Name FROM subdepartments WHERE Code = @SubDepartmentCode AND CompanyId = @CompanyId AND IsActive = TRUE AND IsDeleted = FALSE LIMIT 1) AS SubDepartmentName,
                (SELECT Name FROM businessdomains WHERE Code = @BusinessDomainCode AND CompanyId = @CompanyId AND IsActive = TRUE AND IsDeleted = FALSE LIMIT 1) AS BusinessDomainName",
            new
            {
                DivisionCode = divisionCode,
                DepartmentCode = departmentCode,
                SubDepartmentCode = subDepartmentCode,
                BusinessDomainCode = businessDomainCode,
                CompanyId = companyId
            }, transaction);

        string GetAbbreviation(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            name = name.Trim().ToUpper();

            // Remove noise words
            var noiseWords = new[] { "DIVISION", "DEPARTMENT", "SUB-DEPARTMENT", "SUBDEPARTMENT", "SECTION", "DOMAIN" };
            foreach (var nw in noiseWords)
            {
                name = name.Replace(nw, "").Trim();
            }

            if (string.IsNullOrWhiteSpace(name)) return null;

            // Common dictionary mappings
            var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "MARKETING", "MKT" },
                { "QUALITY ASSURANCE", "QA" },
                { "SOFTWARE DEVELOPMENT", "SD" },
                { "INFORMATION TECHNOLOGY", "IT" },
                { "HUMAN RESOURCES", "HR" },
                { "PRODUCTION", "PROD" },
                { "FINANCE", "FIN" },
                { "TEST", "TST" }
            };

            if (mappings.TryGetValue(name, out string mapped))
                return mapped;

            // If it's already a short abbreviation
            if (name.Length <= 4 && name.All(char.IsLetter))
                return name;

            var words = name.Split(new[] { ' ', '-', '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 1)
            {
                var w = words[0];
                return w.Length > 3 ? w.Substring(0, 3) : w;
            }

            var abbr = "";
            foreach (var word in words)
            {
                if (char.IsLetterOrDigit(word[0]))
                {
                    abbr += word[0];
                }
            }
            return abbr;
        }

        string div = null;
        string dpt = null;
        string sct = null;
        string bsd = null;

        if (cabinetNames != null)
        {
            div = GetAbbreviation((string)cabinetNames.divisionname);
            dpt = GetAbbreviation((string)cabinetNames.departmentname);
            sct = GetAbbreviation((string)cabinetNames.subdepartmentname);
            bsd = GetAbbreviation((string)cabinetNames.businessdomainname);
        }

        string typ = GetAbbreviation(docTypeName) ?? docTypeName.ToUpper();

        // 3. If it is an annexure (parentDocumentId is provided and > 0)
        if (parentDocumentId.HasValue && parentDocumentId.Value > 0)
        {
            var parentDoc = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                 SELECT DocumentNumber FROM documents
                 WHERE Id = @ParentId AND CompanyId = @CompanyId AND IsDeleted = FALSE",
                new { ParentId = parentDocumentId.Value, CompanyId = companyId }, transaction);

            if (parentDoc == null || string.IsNullOrWhiteSpace((string)parentDoc.documentnumber))
                throw new Exception("Parent document not found for annexure generation.");

            string parentNum = (string)parentDoc.documentnumber;

            // Query existing annexures for this parent to determine the next letter suffix
            var existingAnnexures = await _common.QueryAsync<string>(@"
                 SELECT DocumentNumber FROM documents
                 WHERE ParentDocumentId = @ParentId AND CompanyId = @CompanyId AND IsDeleted = FALSE",
                new { ParentId = parentDocumentId.Value, CompanyId = companyId }, transaction);

            var usedLetters = new HashSet<char>();
            foreach (var annNum in existingAnnexures)
            {
                if (string.IsNullOrWhiteSpace(annNum)) continue;
                var parts = annNum.Split('-');
                var lastPart = parts[parts.Length - 1];
                if (lastPart.Length == 1 && char.IsLetter(lastPart[0]))
                {
                    usedLetters.Add(char.ToUpper(lastPart[0]));
                }
            }

            char nextLetter = 'A';
            for (char c = 'A'; c <= 'Z'; c++)
            {
                if (!usedLetters.Contains(c))
                {
                    nextLetter = c;
                    break;
                }
            }

            return $"{parentNum}-{nextLetter}";
        }

        // 4. Otherwise, normal document numbering: Build prefix using only linked cabinet segments
        var segments = new List<string>();
        if (!string.IsNullOrWhiteSpace(div)) segments.Add(div);
        if (!string.IsNullOrWhiteSpace(dpt)) segments.Add(dpt);
        if (!string.IsNullOrWhiteSpace(sct)) segments.Add(sct);
        if (!string.IsNullOrWhiteSpace(bsd)) segments.Add(bsd);
        segments.Add(typ);

        string prefix = string.Join("-", segments) + "-";

        var existingDocs = await _common.QueryAsync<string>(@"
            SELECT DocumentNumber FROM documents
            WHERE CompanyId = @CompanyId
              AND (@DivisionCode IS NULL AND DivisionCode IS NULL OR DivisionCode = @DivisionCode)
              AND (@DepartmentCode IS NULL AND DepartmentCode IS NULL OR DepartmentCode = @DepartmentCode)
              AND (@SubDepartmentCode IS NULL AND SubDepartmentCode IS NULL OR SubDepartmentCode = @SubDepartmentCode)
              AND (@BusinessDomainCode IS NULL AND BusinessDomainCode IS NULL OR BusinessDomainCode = @BusinessDomainCode)
              AND DocumentTypeCode = @DocumentTypeCode
              AND DocumentNumber LIKE @Prefix || '%'
              AND IsDeleted = FALSE",
            new
            {
                CompanyId = companyId,
                DivisionCode = divisionCode,
                DepartmentCode = departmentCode,
                SubDepartmentCode = subDepartmentCode,
                BusinessDomainCode = businessDomainCode,
                DocumentTypeCode = documentTypeCode,
                Prefix = prefix
            }, transaction);

        int maxSeq = 0;
        foreach (var docNum in existingDocs)
        {
            if (string.IsNullOrWhiteSpace(docNum)) continue;
            if (docNum.Length <= prefix.Length) continue;
            var suffix = docNum.Substring(prefix.Length);
            if (suffix.Length >= 3)
            {
                var seqStr = suffix.Substring(0, 3);
                if (int.TryParse(seqStr, out int seqVal))
                {
                    if (seqVal > maxSeq)
                    {
                        maxSeq = seqVal;
                    }
                }
            }
        }

        int nextSeq = maxSeq + 1;
        string seqPart = nextSeq.ToString("D3");
        return $"{prefix}{seqPart}";
    }

    // ================================================================================
    // Word Template Merge -- wired into the live flow at *download* time
    // (DMSDocumentController.DownloadDraftDocument, "download-submitted-document-template"),
    // not at upload/AttachOrUpdateTemplateAsync time. Merging fresh on every download instead
    // of once at upload keeps this correct for two things that are only known/final as of
    // "right now": the signature block reflects however much of the approval workflow has
    // actually happened by the time someone downloads (not a stale snapshot from upload time),
    // and metadata like EffectiveDate isn't even set until the document goes EFFECTIVE, well
    // after content is first uploaded. The uploaded content file itself (Documents.DocumentURL)
    // is left exactly as uploaded -- this only ever produces a derived, in-memory copy.
    //
    // Expected placeholders in the template:
    //   Metadata (anywhere in header/body/footer): {{DocumentTitle}}, {{DocumentNumber}},
    //     {{Version}}, {{EffectiveDate}}, {{ReviewDate}}, {{Supersede}}
    //   Page numbers (anywhere in header/body/footer): {{PageNo}}, {{TotalPages}} -- unlike the
    //     metadata tokens above, these become real Word PAGE/NUMPAGES fields, not static text
    //     (see InsertPageNumberField), since the correct value is different on every page.
    //   Content: {{DocumentContent}} -- replaced with the uploaded content file's body. Only
    //     ever looked for in the document body -- a variable-length content section doesn't
    //     make sense in a header/footer, which is fixed content that repeats identically on
    //     every page.
    //   Signature block: ONE table row containing {{ApproverRole}}, {{ApproverName}},
    //     {{ApproverDesignation}}, {{ApproverSignature}}, {{ApprovalDate}} -- cloned once
    //     per step actually configured on this Document's approval workflow (as few as one,
    //     or many, depending on the policy -- not a fixed 4 roles). Looked for in the body AND
    //     every header/footer, since templates commonly put the full approval matrix in a
    //     footer so it repeats on every printed page (all clones landing in that same footer,
    //     since a footer's content is identical on every page regardless).
    // ================================================================================

    // contentStream is now optional: DocumentVersions.Content (the rich-text editor's HTML, see
    // HtmlToOpenXmlConverter) is preferred whenever it's been saved, since it reflects whatever
    // the user last reviewed/edited there -- the uploaded file might no longer match if they
    // edited the preview. contentStream is the fallback, for documents saved before this HTML
    // content existed, or if HTML conversion ever comes back empty.
    // useWorkingVersion: the caller is an approver / authorizer / author working on the version
    // that is still being prepared (a Draft, VersionType 1) rather than someone reading what is in
    // force. For a document under revision that is the difference between v2.0 and the Effective
    // v1.0 -- without it the download showed the OLD version number, content and approval history
    // to the very person being asked to approve the new one. Everything else (My Documents, View
    // Documents, reports) keeps showing the version in force.
    public async Task<byte[]> MergeDocumentTemplateAsync(
        int documentId, Stream? contentStream, IDbTransaction transaction = null, bool useWorkingVersion = false,
        bool includeDistributionLists = false)
    {
        try
        {

            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            int companyId = int.Parse(_CompanyId);

            //-------------------------------------------------
            // 1. Document metadata (from the DB, not the uploaded file)
            //-------------------------------------------------

            var doc = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT Id, DocumentNumber, Title, DocumentTypeCode, NextReviewDate, ParentDocumentId,
                   DivisionCode, DepartmentCode, SubDepartmentCode, BusinessDomainCode
            FROM Documents
            WHERE Id = @DocumentId AND CompanyId = @CompanyId AND IsDeleted = FALSE;",
                new { DocumentId = documentId, CompanyId = companyId }, transaction);

            if (doc == null)
                throw new CustomException("Document not found.", 404);

            // Prefer the Effective version (2); every document has a Draft version (1) from the
            // moment it's created (see CreateAsync), so this still shows the current working
            // version for a document that hasn't gone Effective yet instead of a blank field.
            // Content comes from the same row -- the rich-text editor's HTML for this version,
            // if it was ever saved (see HtmlToOpenXmlConverter's use below).
            dynamic? currentVersion = null;
            if (useWorkingVersion)
            {
                currentVersion = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT Id, Version, Content, CreatedAt FROM DocumentVersions
                WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId
                  AND VersionType = 1 AND IsActive = TRUE AND COALESCE(IsDeleted, FALSE) = FALSE
                ORDER BY Id DESC LIMIT 1;",
                    new { DocumentId = documentId, CompanyId = companyId }, transaction);
            }

            currentVersion ??= await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT Id, Version, Content, CreatedAt FROM DocumentVersions
            WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId
              AND ((VersionType IN (1, 2) AND IsActive = TRUE)
                   -- An obsoleted document has no active version left: obsoletion archives its issued
                   -- one (VersionType 3, 'Obsoleted'). Without this its download had a blank version
                   -- and fell back to the raw file instead of the content last in force.
                   OR ArchiveReason = 'Obsoleted')
            ORDER BY CASE WHEN VersionType IN (1, 2) THEN 0 ELSE 1 END, VersionType DESC, CreatedAt DESC LIMIT 1;",
                new { DocumentId = documentId, CompanyId = companyId }, transaction);
            string version = (string?)currentVersion?.version ?? "";
            string? versionHtmlContent = (string?)currentVersion?.content;

            // The window of time that belongs to the version being shown: from when it was opened
            // until the next version was. A document is revised through the SAME Documents row, so
            // every approval it has ever had hangs off the one document id -- reading them all put
            // v1.0's approvers (and its authorizer) onto the v2.0 template. The workflow execution
            // that actually decided THIS version is the latest one started inside that window.
            DateTime? versionFrom = currentVersion?.createdat as DateTime?;
            DateTime? versionTo = null;
            int? executionId = null;
            if (versionFrom.HasValue)
            {
                versionTo = await _common.ExecuteScalarAsync<DateTime?>(@"
                SELECT MIN(CreatedAt) FROM DocumentVersions
                WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId
                  AND Id > @VersionId AND COALESCE(IsDeleted, FALSE) = FALSE;",
                    new { DocumentId = documentId, CompanyId = companyId, VersionId = (int)currentVersion!.id }, transaction);

                executionId = await _common.ExecuteScalarAsync<int?>(@"
                SELECT we.Id FROM WorkflowExecutions we
                WHERE we.CompanyId = @CompanyId AND we.EntityType = 'Document' AND we.EntityId = @DocumentId
                  AND we.StartedAt >= @From::timestamp AND (@To::timestamp IS NULL OR we.StartedAt < @To::timestamp)
                ORDER BY we.StartedAt DESC, we.Id DESC LIMIT 1;",
                    new { DocumentId = documentId, CompanyId = companyId, From = versionFrom.Value, To = versionTo }, transaction);
            }

            // Supersede: the version this one replaces. A revision runs on the SAME document (a new version row), so there is no
            // parent document -- the previous version is the one in force before it: the highest version below this one,
            // skipping attempts that were sent back (they never took effect). Same rule as the grids' "previous version" columns.
            // Blank for a first version.
            string supersede = "";
            var versionParts = (version ?? string.Empty).Split('.');
            if (versionParts.Length == 2 && int.TryParse(versionParts[0], out int curMajor) && int.TryParse(versionParts[1], out int curMinor))
            {
                supersede = await _common.ExecuteScalarAsync<string>(@"
                SELECT v.Version FROM DocumentVersions v
                WHERE v.DocumentId = @DocumentId AND v.CompanyId = @CompanyId
                  AND COALESCE(v.IsDeleted, FALSE) = FALSE
                  AND COALESCE(v.ArchiveReason, '') <> 'Reverted'
                  AND v.Version ~ '^[0-9]+\.[0-9]+$'
                  AND (split_part(v.Version, '.', 1)::int, split_part(v.Version, '.', 2)::int) < (@Major, @Minor)
                ORDER BY split_part(v.Version, '.', 1)::int DESC, split_part(v.Version, '.', 2)::int DESC, v.Id DESC
                LIMIT 1;",
                    new { DocumentId = documentId, CompanyId = companyId, Major = curMajor, Minor = curMinor }, transaction) ?? "";
            }

            if (string.IsNullOrWhiteSpace(supersede) && doc.parentdocumentid != null)
            {
                supersede = await _common.ExecuteScalarAsync<string>(@"
                SELECT DocumentNumber FROM Documents WHERE Id = @ParentId AND CompanyId = @CompanyId;",
                    new { ParentId = (int)doc.parentdocumentid, CompanyId = companyId }, transaction) ?? "";
            }

            DateTime? effectiveDate = await _common.ExecuteScalarAsync<DateTime?>(@"
            SELECT dsh.ChangedAt
            FROM DocumentStateHistory dsh
            JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
            WHERE dsh.DocumentId = @DocumentId AND ds.Code = 'EFFECTIVE'
            ORDER BY dsh.ChangedAt DESC LIMIT 1;",
                new { DocumentId = documentId }, transaction);

            // Drives the status watermark stamped across every page (see ApplyStatusWatermark).
            var currentStateCode = await _common.ExecuteScalarAsync<string>(@"
            SELECT ds.Code
            FROM DocumentStateHistory dsh
            JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
            WHERE dsh.DocumentId = @DocumentId
            ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1;",
                new { DocumentId = documentId }, transaction);

            // "Reverted" is not a state of its own: sending a document back for rework returns it
            // to DRAFT and records the reverting execution on that transition row (see
            // SendBackForReworkAsync). A non-null WorkflowExecutionId on a DRAFT transition is
            // therefore what separates a reverted document from one that was never submitted --
            // the same idiom GetMyDraftDocumentsAsync uses for its Draft/Reverted column.
            //
            // Only consulted while the document is actually sitting in DRAFT: a document that was
            // reverted once and has since been resubmitted and approved still carries that history
            // row, and must show APPROVED rather than REVERTED.
            bool isReverted = false;
            if (string.Equals(currentStateCode, "DRAFT", StringComparison.OrdinalIgnoreCase))
            {
                isReverted = await _common.ExecuteScalarAsync<bool>(@"
                SELECT EXISTS(
                    SELECT 1 FROM DocumentStateHistory
                    WHERE DocumentId = @DocumentId
                      AND ToStateId = 1
                      AND WorkflowExecutionId IS NOT NULL);",
                    new { DocumentId = documentId }, transaction);
            }

            string reviewDate = doc.nextreviewdate != null
                ? FormatMergeDate((object)doc.nextreviewdate)
                : "";

            // Issued number if there is one, otherwise what this document would be issued.
            var documentNumberForDisplay =
                await ResolveProposedDocumentNumberAsync(companyId, documentId, transaction) ?? "";

            var placeholders = new Dictionary<string, string>
        {
            { "DocumentTitle", (string)doc.title ?? "" },
            // Before final approval there is no issued number (BL-001), and the template printed
            // an empty "Doc No.". The approver is reviewing a real document and needs to see
            // which one, so it prints the proposal until the real number exists.
            { "DocumentNumber", documentNumberForDisplay },
            { "Version", version },
            { "EffectiveDate", effectiveDate.HasValue ? DateOnly.FromDateTime(effectiveDate.Value).ToString(MergeDateFormat, CultureInfo.InvariantCulture) : "N/A" },
            { "ReviewDate", reviewDate },
            { "Supersede", string.IsNullOrWhiteSpace(supersede) ? "N/A" : supersede }
        };

            //-------------------------------------------------
            // 2. Approvers for this Document's workflow -- however many are actually configured,
            //    not a fixed set of roles. Signature/date are only populated for steps already
            //    actioned; a step still pending is included with a blank signature and date.
            //-------------------------------------------------

            var approvers = (await _common.QueryAsync<dynamic>(@"
            SELECT
                wsd.StepType AS ApproverRole,
                LTRIM(RTRIM(COALESCE(e.firstname,'') || ' ' || COALESCE(e.midname,'') || ' ' || COALESCE(e.lastname,''))) AS ApproverName,
                desig.name AS ApproverDesignation,
                wes.Decision,
                wes.ActionAt,
                es.SignatureURL,
                wes.AssignedUserId AS RawAssignedUserId
            FROM WorkflowExecutionSteps wes
            JOIN WorkflowExecutions we ON we.Id = wes.WorkflowExecutionId
            -- LEFT, not INNER: wsd is only used for display (ApproverRole below) -- a step
            -- whose StepDefinitionId was deleted out from under it (e.g. by a later edit to the
            -- Workflow Policy) would otherwise make that approver vanish from the merged Word
            -- document's signature block entirely, instead of just leaving their role blank.
            LEFT JOIN WorkflowStepDefinitions wsd ON wsd.Id = wes.StepDefinitionId
            LEFT JOIN tblEmployee e ON TRIM(e.empCode) = TRIM(wes.AssignedUserId) AND e.CompanyId = @CompanyId
            LEFT JOIN public.tblempjobprofile ejp ON ejp.empid = e.empid AND ejp.Active = TRUE AND ejp.CompanyId = @CompanyId
            LEFT JOIN public.tblsetupsdetail desig ON desig.sdlid = ejp.dsgid AND desig.CompanyId = @CompanyId
            LEFT JOIN ESignatures es ON TRIM(es.UserId) = TRIM(e.empCode) AND es.CompanyId = @CompanyId AND es.IsActive = TRUE AND es.IsDeleted = FALSE
            WHERE wes.CompanyId = @CompanyId AND we.EntityId = @DocumentId AND we.EntityType = 'Document'
              -- Only the workflow that decided the version being shown (see executionId above); no
              -- execution yet means nobody has acted on this version, so the block stays blank.
              AND we.Id = COALESCE(@ExecutionId::int, -1)
            ORDER BY wes.StepOrder;",
                new { CompanyId = companyId, DocumentId = documentId, ExecutionId = executionId }, transaction)).ToList();

            // Steps 3-5 (template resolution, content, and the actual OpenXML merge) are shared
            // with DocumentRequestComponent.MergeDocumentRequestTemplateAsync -- a pending request
            // being reviewed by an approver needs the exact same "drop this content into the
            // DocumentType's Word template, with whichever approvers are on the workflow so far"
            // treatment as a finalized Document, just sourced from a different table.
            // Who signs each line of the newer block. Resolved here rather than inside the shared
            // merge because only a real Document has a workflow behind it -- a pending Request
            // does not, and passes none.
            var signatories = await ResolveDocumentSignatoriesAsync(
                companyId, documentId, executionId, versionFrom, versionTo, transaction);

            // The Document Users and the Distribution List, printed after the content -- only for the
            // download / preview, and never allowed to stop the document itself from being produced.
            DocumentPreviewListsDto? distributionLists = null;
            if (includeDistributionLists)
            {
                try
                {
                    distributionLists = await GetDocumentPreviewListsAsync(documentId, useWorkingVersion);
                }
                catch (Exception listEx)
                {
                    _logger.LogWarning(listEx, "MergeDocumentTemplateAsync: Distribution List / Document Users could not be read for Document {DocumentId}; downloading without them.", documentId);
                }
            }

            return await MergeContentIntoTemplateAsync(
                (string)doc.documenttypecode,
                (string?)doc.divisioncode, (string?)doc.departmentcode, (string?)doc.subdepartmentcode, (string?)doc.businessdomaincode,
                placeholders, versionHtmlContent, contentStream, approvers,
                ResolveWatermarkText(currentStateCode, isReverted),
                signatories, distributionLists);
        }
        catch(Exception ex)
        {
            throw ex;
        }
    }

    // The uploaded file of the version still being prepared (the Draft), or null when there is none
    // or it has no file of its own. Used when a download is for that working version: the
    // document's own DocumentURL can still point at the version in force.
    public async Task<string?> GetWorkingVersionDocumentUrlAsync(int documentId)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int companyId = int.Parse(_CompanyId);

        return await _common.ExecuteScalarAsync<string?>(@"
            SELECT NULLIF(TRIM(DocumentURL), '') FROM DocumentVersions
            WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId
              AND VersionType = 1 AND IsActive = TRUE AND COALESCE(IsDeleted, FALSE) = FALSE
            ORDER BY Id DESC LIMIT 1;",
            new { DocumentId = documentId, CompanyId = companyId });
    }

    // Shared core of the template merge: resolves the DocumentType's Word template for the given
    // cabinet placement, drops in the content (rich-text HTML if present, else the uploaded
    // file's own body) and a signature-block row per approver. See MergeDocumentTemplateAsync
    // (finalized Documents) and DocumentRequestComponent.MergeDocumentRequestTemplateAsync
    // (pending requests) for the two callers -- everything past "which template, whose
    // approvers, what content" is identical between them.
    public async Task<byte[]> MergeContentIntoTemplateAsync(
        string documentTypeCode,
        string? divisionCode,
        string? departmentCode,
        string? subDepartmentCode,
        string? businessDomainCode,
        Dictionary<string, string> placeholders,
        string? htmlContent,
        Stream? contentStream,
        List<dynamic> approvers,
        string? watermarkText = null,
        Dictionary<string, List<Signatory>>? signatories = null,
        DocumentPreviewListsDto? distributionLists = null)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int companyId = int.Parse(_CompanyId);

        //-------------------------------------------------
        // The DocumentType's Word template
        //-------------------------------------------------

        // Same scoped-then-default resolution as AttachOrUpdateTemplateAsync -- a DocumentType
        // can have more than one active Template row (per cabinet scope, plus an IsDefault
        // fallback); this picks the one that actually applies to this document's placement.
        var templatePath = await _common.ExecuteScalarAsync<string>(@"
            SELECT TemplateFileUrl FROM Templates
            WHERE DocumentTypeCode = @DocumentTypeCode AND CompanyId = @CompanyId
              AND TemplateType IN (1,2) AND IsActive = TRUE AND IsDeleted = FALSE
              AND (
                    IsDefault = TRUE
                    OR (
                        (((DivisionCode IS NULL OR DivisionCode = '') AND (@DivisionCode IS NULL OR @DivisionCode = '')) OR DivisionCode = @DivisionCode)
                        AND (((DepartmentCode IS NULL OR DepartmentCode = '') AND (@DepartmentCode IS NULL OR @DepartmentCode = '')) OR DepartmentCode = @DepartmentCode)
                        AND (((SubDepartmentCode IS NULL OR SubDepartmentCode = '') AND (@SubDepartmentCode IS NULL OR @SubDepartmentCode = '')) OR SubDepartmentCode = @SubDepartmentCode)
                        AND (((BusinessDomainCode IS NULL OR BusinessDomainCode = '') AND (@BusinessDomainCode IS NULL OR @BusinessDomainCode = '')) OR BusinessDomainCode = @BusinessDomainCode)
                    )
                  )
            ORDER BY IsDefault ASC
            LIMIT 1;",
            new
            {
                DocumentTypeCode = documentTypeCode,
                CompanyId = companyId,
                DivisionCode = divisionCode,
                DepartmentCode = departmentCode,
                SubDepartmentCode = subDepartmentCode,
                BusinessDomainCode = businessDomainCode
            });

        if (string.IsNullOrWhiteSpace(templatePath))
            throw new CustomException("No Word template configured for this Document Type.", 404);

        var templateFullPath = DmsPaths.WebRootCombine(templatePath.TrimStart('/'));
        if (!File.Exists(templateFullPath))
            throw new CustomException("Template file is missing on disk.", 404);

        //-------------------------------------------------
        // Content: the rich-text editor's HTML if it was saved (reflects whatever the user
        // actually reviewed/edited there), otherwise the uploaded file's own body (the
        // page-setup sectPr is excluded -- that belongs to the uploaded file's own page
        // layout, not the template's).
        //-------------------------------------------------

        // Pictures in the content: collected here, added to the template's package once it is open (below). Without this
        // every picture was lost -- a Word body only references its images, and the editor's <img> was never converted.
        var contentImages = new MergeImageSet();

        List<OpenXmlElement> contentBodyElements;
        if (!string.IsNullOrWhiteSpace(htmlContent))
        {
            contentBodyElements = HtmlToOpenXmlConverter.Convert(htmlContent, contentImages);
        }
        else if (contentStream != null && contentStream.Length > 0)
        {
            // Buffered into a private MemoryStream rather than opening the caller's stream
            // directly -- WordprocessingDocument.Open wants to own/seek the stream freely, and
            // the caller's stream (e.g. a FileStream held open by the download endpoint) may be
            // needed again or simply shouldn't be handed over.
            using var bufferedContentStream = new MemoryStream();
            contentStream.Position = 0;
            await contentStream.CopyToAsync(bufferedContentStream);
            bufferedContentStream.Position = 0;

            using var contentDoc = WordprocessingDocument.Open(bufferedContentStream, false);
            var contentBody = contentDoc.MainDocumentPart?.Document?.Body
                ?? throw new CustomException("Uploaded content file is not a valid Word document.", 400);

            contentBodyElements = contentBody.Elements()
                .Where(el => el is not SectionProperties)
                .Select(el => el.CloneNode(true))
                .ToList();

            // The images live in the uploaded file's package, which is only open here.
            contentImages.CollectFrom(contentDoc.MainDocumentPart!, contentBodyElements);
        }
        else
        {
            throw new CustomException("No content available (neither saved rich-text content nor an uploaded content file).", 400);
        }

        //-------------------------------------------------
        // Merge everything into a copy of the template
        //-------------------------------------------------

        using var outputStream = new MemoryStream();
        using (var templateFileStream = new FileStream(templateFullPath, FileMode.Open, FileAccess.Read))
        {
            await templateFileStream.CopyToAsync(outputStream);
        }
        outputStream.Position = 0;

        using (var wordDoc = WordprocessingDocument.Open(outputStream, true))
        {
            var mainPart = wordDoc.MainDocumentPart ?? throw new CustomException("Template file is invalid.", 400);
            var body = mainPart.Document.Body ?? throw new CustomException("Template file is invalid.", 400);

            // Each container is paired with the OpenXmlPart that actually owns it -- every
            // part (the main document, and each individual header/footer) has its own
            // separate image-relationship id space in the OOXML package, so an image
            // embedded into a footer MUST be added via that footer's own part, not
            // mainPart. Using the wrong part silently produces a relationship id the
            // owning part's XML can't resolve -- Word shows nothing, no error.
            // Stamped before the header/footer parts are enumerated below, so a header created
            // here for a template that had none is picked up by that same enumeration.
            ApplyStatusWatermark(mainPart, watermarkText);

            var textContainers = new List<(OpenXmlElement Element, OpenXmlPart Part)> { (body, mainPart) };
            textContainers.AddRange(mainPart.HeaderParts.Select(h => ((OpenXmlElement)h.Header, (OpenXmlPart)h)));
            textContainers.AddRange(mainPart.FooterParts.Select(f => ((OpenXmlElement)f.Footer, (OpenXmlPart)f)));

            foreach (var (container, _) in textContainers)
            {
                foreach (var placeholder in placeholders)
                    ReplacePlaceholderText(container, "{{" + placeholder.Key + "}}", placeholder.Value);

                // Templates authored before {{PageNo}}/{{TotalPages}} existed write literal
                // "Page No. x of y" instead -- confirmed twice now across two independently
                // re-uploaded SOP templates, both using this exact wording, so it's evidently a
                // copy-pasted convention rather than a one-off. Re-uploading a template (the
                // normal way to change one) always drops back to whatever the uploaded file
                // itself contains -- there's no way to "fix a template" that survives its next
                // re-upload except handling this at merge time, so this recognizes that legacy
                // wording and normalizes it to the real tokens before the field-insertion step
                // below, rather than requiring every template file to be hand-edited once and
                // then again on every future re-upload.
                NormalizeLegacyPageNumberPlaceholder(container);

                // {{PageNo}}/{{TotalPages}} aren't known values like the placeholders above --
                // they need to become real, auto-updating Word PAGE/NUMPAGES fields (see
                // InsertPageNumberFields) so each printed/exported page shows its own actual
                // number, not a static value baked in at merge time. Both are resolved together,
                // in one pass per paragraph: a paragraph containing "Page No. {{PageNo}} of
                // {{TotalPages}}" has both tokens sharing the same paragraph, and inserting a
                // real field for one destroys its own non-text field-code elements the moment a
                // second, separate pass collapses that paragraph's runs back down to plain text.
                InsertPageNumberFields(container, PageFieldPlaceholders);
            }

            // The content's pictures go into the template's package and its drawings are pointed at them.
            contentImages.AttachTo(mainPart, contentBodyElements);

            InsertContentPlaceholder(body, "{{DocumentContent}}", contentBodyElements);

            // Straight after the content, in the same place the content sits (inside the template's content box when it
            // has one), so the lists stay with the document's text, line up with the box and come ahead of the
            // approval / signature block -- which these templates keep in the footer. Content that sits directly in
            // the body gets the lists after it, lined up with the template's header box.
            if (distributionLists != null)
            {
                var sectionProperties = body.Elements<SectionProperties>().LastOrDefault();
                RemoveTrailingBlankContent(contentBodyElements);

                OpenXmlElement? lastContent = contentBodyElements.LastOrDefault(e => e.Parent != null);
                bool insideCell = lastContent?.Ancestors<TableCell>().Any() == true;
                var (listIndent, listWidth) = insideCell ? (0, 0) : HeaderBoxGeometry(mainPart, sectionProperties);
                var listElements = BuildDistributionListElements(distributionLists, listIndent, listWidth);

                if (lastContent != null)
                {
                    OpenXmlElement previous = lastContent;
                    foreach (var element in listElements)
                    {
                        previous.InsertAfterSelf(element);
                        previous = element;
                    }
                }
                else
                {
                    foreach (var element in listElements)
                    {
                        if (sectionProperties != null) body.InsertBefore(element, sectionProperties);
                        else body.AppendChild(element);
                    }
                }
            }

            // The signature block's template row can live in the body, or (as in the SOP
            // template) in a footer so the full approval matrix repeats on every page --
            // check every text container, not just the body. drawingId is threaded through
            // and incremented for every embedded signature image across all containers --
            // OOXML requires each drawing's non-visual id to be unique document-wide, and a
            // fixed id (as this used to hardcode) corrupts the file once 2+ approvers both
            // have a saved signature.
            uint drawingId = 1;
            foreach (var (container, ownerPart) in textContainers)
            {
                // Older templates repeat one row per approver; the newer ones carry a fixed
                // Written/Reviewed/Approved/Authorized block. Each of these does nothing on the
                // other template, so both can run and either style works.
                PopulateSignatureBlock(ownerPart, container, approvers, ref drawingId);

                if (signatories != null)
                    PopulateRoleSignatureBlock(ownerPart, container, signatories, ref drawingId);
            }

            // Last, so rows added to the signature block above are sized too.
            AlignTablesToHeaderBox(mainPart, body.Elements<SectionProperties>().LastOrDefault(), contentBodyElements);

            mainPart.Document.Save();
        }

        return outputStream.ToArray();
    }

    // The content often ends in a few empty lines (the editor leaves them). Left in, they sit between the text and the
    // lists. Drops them from the end of the inserted content, under the same rule as RemoveTrailingEmptyParagraphs.
    private static void RemoveTrailingBlankContent(List<OpenXmlElement> content)
    {
        while (content.Count > 1 && content[^1] is Paragraph last && last.Parent != null)
        {
            bool hasText = !string.IsNullOrWhiteSpace(last.InnerText);
            bool hasOther = last.Descendants().Any(d =>
                d is Drawing || d is Picture || d is Break || d is SectionProperties || d is FieldChar || d is SimpleField);
            bool shapesLayout = last.ParagraphProperties?.PageBreakBefore != null
                || last.ParagraphProperties?.SectionProperties != null;
            if (hasText || hasOther || shapesLayout) break;
            last.Remove();
            content.RemoveAt(content.Count - 1);
        }
    }

    // Removes the empty paragraphs at the very end of the body. A paragraph only counts as empty when it has no text and
    // nothing else that matters (a picture, a page / section break, a field), so nothing visible is ever lost.
    private static void RemoveTrailingEmptyParagraphs(Body body)
    {
        while (body.Elements().LastOrDefault(e => e is not SectionProperties) is Paragraph last)
        {
            bool hasText = !string.IsNullOrWhiteSpace(last.InnerText);
            bool hasOther = last.Descendants().Any(d =>
                d is Drawing || d is Picture || d is Break || d is SectionProperties || d is FieldChar || d is SimpleField);
            // A paragraph that carries a page break before it, or a section break, shapes the layout.
            bool shapesLayout = last.ParagraphProperties?.PageBreakBefore != null
                || last.ParagraphProperties?.SectionProperties != null;
            if (hasText || hasOther || shapesLayout) break;
            last.Remove();
        }
    }

    // The Distribution List and Document Users as two small tables ending the document, the same content the Preview
    // screen shows. A blank Division / Department / Sub Department or Role reads "All".
    // The template's header box is the frame of the page: it starts left of the text margin and is wider than the text
    // area. Every table that is meant to span the page takes exactly its width and indent, so the edges line up all the
    // way down: the content's tables (made 100% of the text area by MakeTablesFullWidth, so they sat inside the header),
    // and the template's own content box and signature block, which some templates define slightly wider or narrower.
    // Content inside a template content box already fills that box and is left alone.
    private static void AlignTablesToHeaderBox(MainDocumentPart mainPart, SectionProperties? sectionProperties, List<OpenXmlElement> content)
    {
        var (indent, width) = HeaderBoxGeometry(mainPart, sectionProperties);
        var pageSize = sectionProperties?.GetFirstChild<PageSize>();
        var margin = sectionProperties?.GetFirstChild<PageMargin>();
        if (width <= 0 || pageSize?.Width == null || margin?.Left == null || margin.Right == null) return;
        int textWidth = (int)pageSize.Width.Value - (int)margin.Left.Value - (int)margin.Right.Value;

        static int GridWidth(Table table) => table.GetFirstChild<TableGrid>()?.Elements<GridColumn>()
            .Sum(c => int.TryParse(c.Width?.Value, out var w) ? w : 0) ?? 0;

        // A template table counts as page-spanning when it is already within 10% of the header's width; anything else
        // (a small logo or stamp box) was made that size on purpose.
        bool SpansPage(Table table)
        {
            var tableWidth = table.GetFirstChild<TableProperties>()?.TableWidth;
            int own = int.TryParse(tableWidth?.Width?.Value, out var w)
                ? tableWidth!.Type?.Value == TableWidthUnitValues.Pct ? textWidth * w / 5000
                : tableWidth.Type?.Value == TableWidthUnitValues.Dxa ? w : 0
                : 0;
            if (own <= 0) own = GridWidth(table);
            return Math.Abs(own - width) <= width / 10;
        }

        var body = mainPart.Document.Body!;
        var tables = body.Elements<Table>().Where(t => content.Contains(t) || SpansPage(t))
            .Concat(mainPart.FooterParts.SelectMany(f => f.Footer.Elements<Table>()).Where(SpansPage))
            .ToList();

        foreach (var table in tables)
        {
            var props = table.GetFirstChild<TableProperties>();
            if (props == null) continue;
            props.TableWidth = new TableWidth { Type = TableWidthUnitValues.Dxa, Width = width.ToString(CultureInfo.InvariantCulture) };
            props.TableJustification = null;
            props.TableIndentation = new TableIndentation { Type = TableWidthUnitValues.Dxa, Width = indent };

            // The column widths follow the table, keeping their proportions.
            int current = GridWidth(table);
            if (current <= 0) continue;

            string Scale(string? value) => int.TryParse(value, out var w)
                ? ((int)Math.Round(w * (double)width / current)).ToString(CultureInfo.InvariantCulture) : value ?? "0";

            foreach (var column in table.GetFirstChild<TableGrid>()!.Elements<GridColumn>()) column.Width = Scale(column.Width?.Value);
            foreach (var cell in table.Elements<TableRow>().SelectMany(r => r.Elements<TableCell>()))
            {
                var cellWidth = cell.TableCellProperties?.TableCellWidth;
                if (cellWidth?.Type?.Value == TableWidthUnitValues.Dxa) cellWidth.Width = Scale(cellWidth.Width?.Value);
            }
        }
    }

    // Where the template's header box sits, so the lists can line up with it: the template's header table often
    // starts left of the text margin and runs wider than the text area. Returns (indent, width) in dxa, or
    // (0, 0) when no header table is found -- then the lists keep the text-area width.
    private static (int indent, int width) HeaderBoxGeometry(MainDocumentPart mainPart, SectionProperties? sectionProperties)
    {
        try
        {
            var pageSize = sectionProperties?.GetFirstChild<PageSize>();
            var margin = sectionProperties?.GetFirstChild<PageMargin>();
            if (pageSize?.Width == null || margin?.Left == null || margin.Right == null) return (0, 0);
            int textWidth = (int)pageSize.Width.Value - (int)margin.Left.Value - (int)margin.Right.Value;

            foreach (var header in mainPart.HeaderParts)
            {
                var table = header.Header?.Descendants<Table>().FirstOrDefault();
                var props = table?.GetFirstChild<TableProperties>();
                var tableWidth = props?.TableWidth;
                if (tableWidth?.Width == null || !int.TryParse(tableWidth.Width.Value, out var w)) continue;

                int width = tableWidth.Type?.Value == TableWidthUnitValues.Pct ? textWidth * w / 5000
                          : tableWidth.Type?.Value == TableWidthUnitValues.Dxa ? w : 0;
                int indent = props!.TableIndentation?.Width?.Value is int i ? i : 0;
                if (width > 0) return (indent, width);
            }
        }
        catch { /* alignment is cosmetic; never fail the download over it */ }
        return (0, 0);
    }

    private static List<OpenXmlElement> BuildDistributionListElements(DocumentPreviewListsDto lists, int indent = 0, int width = 0)
    {
        const string fontSize = "18";
        const string headingSize = "28"; // half-points: 14 pt

        Paragraph MakeParagraph(string text, bool bold, bool italic = false, string? spaceBefore = null, bool keepNext = false, string? size = null, bool inCell = false)
        {
            var runProps = new RunProperties();
            if (bold) runProps.Append(new Bold());
            if (italic) runProps.Append(new Italic());
            runProps.Append(new DocumentFormat.OpenXml.Wordprocessing.FontSize { Val = size ?? fontSize });
            var p = new Paragraph();
            bool indented = indent != 0 && !inCell;
            if (keepNext || spaceBefore != null || indented)
            {
                // Schema order: keepNext before spacing. keepNext keeps a heading with the table under it, so the
                // heading is never left alone at the bottom of a page.
                var pPr = new ParagraphProperties();
                if (keepNext) pPr.Append(new KeepNext());
                if (spaceBefore != null) pPr.Append(new SpacingBetweenLines { Before = spaceBefore, After = "60" });
                if (indented) pPr.Append(new Indentation { Left = indent.ToString(CultureInfo.InvariantCulture) });
                p.Append(pPr);
            }
            p.Append(new Run(runProps, new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
            return p;
        }

        TableCell MakeCell(string text, bool bold, bool keepNext = false)
        {
            var cell = new TableCell(new TableCellProperties(new TableCellMargin(
                new LeftMargin { Width = "80", Type = TableWidthUnitValues.Dxa },
                new RightMargin { Width = "80", Type = TableWidthUnitValues.Dxa })));
            cell.Append(MakeParagraph(text, bold, keepNext: keepNext, inCell: true));
            return cell;
        }

        Table MakeTable(string[] headers, List<string[]> rows)
        {
            var borders = new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
                new LeftBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
                new BottomBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
                new RightBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
                new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" });
            var tableProps = new TableProperties(
                width > 0
                    ? new TableWidth { Width = width.ToString(CultureInfo.InvariantCulture), Type = TableWidthUnitValues.Dxa }
                    : new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct });
            // Schema order: width, indent, borders.
            if (width > 0) tableProps.Append(new TableIndentation { Width = indent, Type = TableWidthUnitValues.Dxa });
            tableProps.Append(borders);
            var table = new Table(tableProps);

            // The columns share the width evenly. With a width given (lined up with the template's header box) the grid says so.
            // Without one the table is "100%" and carries NO grid, exactly like the document's own content tables (see
            // HtmlToOpenXmlConverter.ConvertTable): Word fills the width from the 100%, and Google Docs, which reads a grid
            // literally, then fills the room too instead of stopping at a fixed 9000-twip grid that is narrower than the content box.
            if (width > 0)
            {
                var grid = new TableGrid();
                for (int i = 0; i < headers.Length; i++)
                    grid.Append(new GridColumn { Width = (width / headers.Length).ToString() });
                table.Append(grid);
            }

            var headerRow = new TableRow(new TableRowProperties(new TableHeader()));
            // The header row and the first row stay with what follows them, so a table never starts with only its
            // header at the bottom of a page.
            foreach (var h in headers) headerRow.Append(MakeCell(h, true, keepNext: true));
            table.Append(headerRow);

            for (int i = 0; i < rows.Count; i++)
            {
                var row = new TableRow(new TableRowProperties(new CantSplit()));
                foreach (var c in rows[i]) row.Append(MakeCell(c, false, keepNext: i == 0 && rows.Count > 1));
                table.Append(row);
            }
            return table;
        }

        string Or(string? v, string fallback) => string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();

        var elements = new List<OpenXmlElement>
        {
            MakeParagraph("Distribution List", bold: true, spaceBefore: "240", keepNext: true, size: headingSize)
        };

        if (lists.DistributionList.Count > 0)
        {
            elements.Add(MakeTable(
                // Role first (client request), as on the Distribution List screens.
                new[] { "Role", "Division", "Department", "Sub Department", "Distribution Type" },
                lists.DistributionList.Select(d => new[]
                {
                    Or(d.Role, "All"), Or(d.Division, "All"), Or(d.Department, "All"), Or(d.SubDepartment, "All"),
                    Or(d.DistributionType, "")
                }).ToList()));
        }
        else
        {
            elements.Add(MakeParagraph("No Distribution List.", bold: false, italic: true));
        }

        elements.Add(MakeParagraph("Document Users", bold: true, spaceBefore: "240", keepNext: true, size: headingSize));
        if (lists.UserList.Count > 0)
        {
            elements.Add(MakeTable(
                new[] { "Division", "Department", "Sub Department", "Role", "Employees Selected" },
                lists.UserList.Select(u => new[]
                {
                    Or(u.Division, "All"), Or(u.Department, "All"), Or(u.SubDepartment, "All"),
                    Or(u.Role, "All"), u.SelectedEmployees.ToString(CultureInfo.InvariantCulture)
                }).ToList()));
        }
        else
        {
            elements.Add(MakeParagraph("No Document Users.", bold: false, italic: true));
        }

        // Word needs a paragraph after a table that ends the body's content.
        elements.Add(new Paragraph());
        return elements;
    }

    // Replaces a {{placeholder}} token with a value, anywhere it appears within root. Handles
    // a placeholder split across multiple runs (Word does this sometimes, e.g. after spell-
    // check) by collapsing the whole paragraph's text down to a single run once a match is
    // found -- everything else in that paragraph's text (surrounding labels, etc.) is kept,
    // only its per-run formatting is simplified to the first run's formatting. Paragraphs
    // that don't contain the placeholder are left completely untouched.
    /// <summary>
    /// Matches a placeholder by its token, tolerating whitespace inside the braces: both
    /// "{{DocumentTitle}}" and "{{ DocumentTitle }}" match. The templates are authored in Word by
    /// different people and the two spellings are both in use, so matching the exact string left
    /// whole templates unsubstituted.
    /// </summary>
    private static System.Text.RegularExpressions.Regex PlaceholderPattern(string placeholder)
    {
        var token = placeholder.Trim();
        if (token.StartsWith("{{")) token = token[2..];
        if (token.EndsWith("}}")) token = token[..^2];
        token = token.Trim();

        return new System.Text.RegularExpressions.Regex(
            @"\{\{\s*" + System.Text.RegularExpressions.Regex.Escape(token) + @"\s*\}\}",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    /// <summary>True if this element contains the placeholder anywhere in its text.</summary>
    private static bool ContainsPlaceholder(OpenXmlElement root, string placeholder) =>
        PlaceholderPattern(placeholder).IsMatch(
            string.Concat(root.Descendants<Text>().Select(t => t.Text)));

    private static void ReplacePlaceholderText(OpenXmlElement root, string placeholder, string value)
    {
        foreach (var paragraph in root.Descendants<Paragraph>().ToList())
        {
            var runs = paragraph.Elements<Run>().ToList();
            if (runs.Count == 0) continue;

            string fullText = string.Concat(runs.SelectMany(r => r.Elements<Text>().Select(t => t.Text)));
            var pattern = PlaceholderPattern(placeholder);
            if (!pattern.IsMatch(fullText)) continue;

            string replaced = pattern.Replace(fullText, value ?? string.Empty);

            var firstRun = runs[0];
            var firstText = firstRun.Elements<Text>().FirstOrDefault();
            if (firstText == null)
            {
                firstText = new Text();
                firstRun.AppendChild(firstText);
            }
            firstText.Text = replaced;
            firstText.Space = SpaceProcessingModeValues.Preserve;

            foreach (var extraText in firstRun.Elements<Text>().Skip(1).ToList())
                extraText.Remove();

            for (int i = 1; i < runs.Count; i++)
                runs[i].Remove();
        }
    }

    // Matches a bare "x ... of ... y" -- the shared core of every legacy (pre-{{PageNo}}) page
    // number placeholder seen so far, regardless of what label precedes it: "Page No. x of y" in
    // one template, plain "Page x of y" (no "No" at all, and "Page x" as a single combined run
    // rather than separate "Page"/"No."/"x" runs) in another. Different Document Types can have
    // completely different templates/authors, so this deliberately does NOT anchor on "Page" or
    // "No" at all -- only on x/of/y, which is what's actually common across them. \b around x/y
    // keeps this from ever matching a real word merely containing those letters; "x of y" as a
    // bare three-token phrase essentially never occurs in real prose otherwise.
    private static readonly System.Text.RegularExpressions.Regex LegacyPageNumberPattern =
        new(@"\bx\b(\s*of\s*)\by\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // See the call site's comment for why this exists. Rewrites a paragraph's own text (the
    // same run-collapsing approach ReplacePlaceholderText uses) so a legacy "x ... of ... y"
    // placeholder becomes "{{PageNo}} ... of ... {{TotalPages}}", ready for InsertPageNumberFields
    // to turn into a real field right after this runs. Replaces ONLY the x/y tokens themselves
    // (via the captured "of" group) -- whatever label precedes "x" (or follows "y") is left
    // exactly as the template wrote it, so this never introduces text the template didn't
    // already have (e.g. never turns a template's own "Page x of y" into a doubled-up
    // "Page No. x of y" that only matches how a DIFFERENT template happened to word it).
    private static void NormalizeLegacyPageNumberPlaceholder(OpenXmlElement root)
    {
        foreach (var paragraph in root.Descendants<Paragraph>().ToList())
        {
            var runs = paragraph.Elements<Run>().ToList();
            if (runs.Count == 0) continue;

            string fullText = string.Concat(runs.SelectMany(r => r.Elements<Text>().Select(t => t.Text)));
            var match = LegacyPageNumberPattern.Match(fullText);
            if (!match.Success) continue;

            string replaced = fullText[..match.Index] + "{{PageNo}}" + match.Groups[1].Value + "{{TotalPages}}" + fullText[(match.Index + match.Length)..];

            var firstRun = runs[0];
            var firstText = firstRun.Elements<Text>().FirstOrDefault();
            if (firstText == null)
            {
                firstText = new Text();
                firstRun.AppendChild(firstText);
            }
            firstText.Text = replaced;
            firstText.Space = SpaceProcessingModeValues.Preserve;

            foreach (var extraText in firstRun.Elements<Text>().Skip(1).ToList())
                extraText.Remove();

            for (int i = 1; i < runs.Count; i++)
                runs[i].Remove();
        }
    }

    // {{PageNo}} / {{TotalPages}} -> the Word field instruction each becomes. Kept together so
    // a paragraph containing both (e.g. "Page No. {{PageNo}} of {{TotalPages}}") is resolved in
    // one InsertPageNumberFields pass -- see that method for why processing them as two
    // separate passes over the same paragraph corrupts the first field inserted.
    private static readonly Dictionary<string, string> PageFieldPlaceholders = new()
    {
        { "{{PageNo}}", "PAGE" },
        { "{{TotalPages}}", "NUMPAGES" },
    };

    // Replaces every {{placeholder}} token in placeholderToField with a real, auto-updating Word
    // field (PAGE/NUMPAGES) instead of static text -- unlike ReplacePlaceholderText's values,
    // "what page is this" has no single answer at merge time: the same footer paragraph lands on
    // every page of the final document, and each occurrence needs to show that page's own
    // number. Builds the standard begin/instrText/separate/cached-value/end field-code run
    // sequence Word itself writes for Insert > Page Number, so both Word and Google Docs
    // recalculate it like any other page-number field.
    //
    // All tokens are resolved in a single left-to-right pass per paragraph, not one call per
    // token: a field's begin/instrText/separate/end runs aren't Text elements, so a second call
    // re-collapsing the same paragraph's runs (the same technique ReplacePlaceholderText uses)
    // can't see them in that concatenation and wholesale rebuilds the paragraph as if they were
    // never there, discarding the first field's XML down to its leftover cached-value text.
    private static void InsertPageNumberFields(OpenXmlElement root, Dictionary<string, string> placeholderToField)
    {
        foreach (var paragraph in root.Descendants<Paragraph>().ToList())
        {
            var runs = paragraph.Elements<Run>().ToList();
            if (runs.Count == 0) continue;

            string fullText = string.Concat(runs.SelectMany(r => r.Elements<Text>().Select(t => t.Text)));
            if (!placeholderToField.Keys.Any(fullText.Contains)) continue;

            var rPr = runs[0].RunProperties?.CloneNode(true) as RunProperties;

            Run MakeRun(OpenXmlElement content)
            {
                var r = new Run();
                if (rPr != null) r.RunProperties = (RunProperties)rPr.CloneNode(true);
                r.AppendChild(content);
                return r;
            }
            Run MakeTextRun(string text) => MakeRun(new Text(text) { Space = SpaceProcessingModeValues.Preserve });

            var newRuns = new List<Run>();
            int pos = 0;
            while (pos < fullText.Length)
            {
                int bestIdx = -1;
                string bestPlaceholder = "";
                string bestField = "";
                foreach (var (ph, field) in placeholderToField)
                {
                    int idx = fullText.IndexOf(ph, pos, StringComparison.Ordinal);
                    if (idx >= 0 && (bestIdx == -1 || idx < bestIdx))
                    {
                        bestIdx = idx;
                        bestPlaceholder = ph;
                        bestField = field;
                    }
                }
                if (bestIdx < 0)
                {
                    newRuns.Add(MakeTextRun(fullText[pos..]));
                    break;
                }

                if (bestIdx > pos)
                    newRuns.Add(MakeTextRun(fullText[pos..bestIdx]));
                newRuns.Add(MakeRun(new FieldChar { FieldCharType = FieldCharValues.Begin }));
                newRuns.Add(MakeRun(new FieldCode($" {bestField} ") { Space = SpaceProcessingModeValues.Preserve }));
                newRuns.Add(MakeRun(new FieldChar { FieldCharType = FieldCharValues.Separate }));
                // Cached display value -- shown only until Word/Google Docs recalculates the
                // field (which happens automatically on open/print, same as any Word field).
                newRuns.Add(MakeTextRun("1"));
                newRuns.Add(MakeRun(new FieldChar { FieldCharType = FieldCharValues.End }));
                pos = bestIdx + bestPlaceholder.Length;
            }

            foreach (var r in newRuns)
                runs[0].InsertBeforeSelf(r);
            foreach (var r in runs)
                r.Remove();
        }
    }

    // Finds the paragraph containing the content placeholder and replaces it with the
    // uploaded file's (already-cloned, detached) body elements, in order.
    private static void InsertContentPlaceholder(Body templateBody, string placeholder, List<OpenXmlElement> contentElements)
    {
        var contentPattern = PlaceholderPattern(placeholder);
        var targetParagraph = templateBody.Descendants<Paragraph>()
            .FirstOrDefault(p => contentPattern.IsMatch(
                string.Concat(p.Descendants<Text>().Select(t => t.Text))));

        if (targetParagraph == null)
            return; // Template doesn't have a content placeholder -- nothing to insert.

        MakeTablesFullWidth(contentElements);

        foreach (var element in contentElements)
            targetParagraph.InsertBeforeSelf(element);

        targetParagraph.Remove();
    }

    // Every table in the inserted content -- including one nested inside another table's cell -- is
    // stretched to the full width of whatever holds it.
    //
    // Their width was left as "auto" (or a fixed number of twips from the file they came from). Google
    // Docs lays an auto-width table out across the available width, but Word shrinks it to fit its
    // content and pins it to the left -- which is why a nested table, such as the Change History table,
    // sat as a small block on the left in Word and was only full width in Google Docs. A width stated as
    // 100% (50ths of a percent, so 5000) means the same thing to both.
    //
    // The table indent is cleared because a 100%-wide table that also starts inset from the left would
    // run past the right edge by that much, and the layout is set back to autofit so the columns spread
    // out to the new width instead of staying at their old fixed sizes.
    private static void MakeTablesFullWidth(IEnumerable<OpenXmlElement> elements)
    {
        foreach (var element in elements)
        {
            var tables = element is Table own
                ? new[] { own }.Concat(own.Descendants<Table>())
                : element.Descendants<Table>();

            foreach (var table in tables.ToList())
            {
                var properties = table.GetFirstChild<TableProperties>();
                if (properties == null)
                {
                    properties = new TableProperties();
                    table.PrependChild(properties);
                }

                properties.TableWidth = new TableWidth { Type = TableWidthUnitValues.Pct, Width = "5000" };
                properties.TableIndentation = new TableIndentation { Width = 0, Type = TableWidthUnitValues.Dxa };
                properties.TableLayout = null;
            }
        }
    }

    // Finds the signature block's template row (the one containing {{ApproverRole}}) within the
    // given container -- body, a header, or a footer -- and clones it once per actual approver
    // on this document's workflow -- as many rows as are actually configured, not a fixed set of
    // roles. Called once per text container (see callers); most templates only have the row in
    // one of them, so this is a no-op for the rest.
    /// <summary>
    /// What an empty cell of the signature block shows. A blank reads as something the system
    /// failed to print; this says the step has not happened, or that there is nothing on file.
    /// The same convention the header already uses for Effective Date and Supersede.
    /// </summary>
    private const string SignatureCellWhenEmpty = "N/A";

    private static string OrNotApplicable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? SignatureCellWhenEmpty : value;

    /// <summary>One line of the fixed signature block.</summary>
    public sealed class Signatory
    {
        public string Name { get; init; } = string.Empty;
        public string Designation { get; init; } = string.Empty;

        // The person's role (People Partners role on their job profile) -- what the current templates'
        // signature block shows in place of the designation.
        public string Role { get; init; } = string.Empty;
        public string? SignatureUrl { get; init; }
        public DateTime? Date { get; init; }
    }

    /// <summary>
    /// Who signs each line of the new templates' signature block, and when.
    ///
    /// Written By is the person who authored the document. Reviewed By and Approved By come from
    /// the approval chain -- the first step to act and the last -- so a two-stage policy shows two
    /// different people, and a single-stage policy shows the same person on both lines, which is
    /// what actually happened. Authorized By is the post-training authorisation that makes the
    /// document effective.
    ///
    /// A line whose event has not happened yet is left blank rather than filled with something
    /// that did not occur; the block fills in as the document moves through its workflow.
    /// </summary>
    /// <summary>
    /// Who signs each line of the block, and when.
    ///
    /// Written By is whoever raised the document. Reviewed By is every INTERMEDIATE approver --
    /// those leading up to the final one -- and Approved By is that final approver. A single-step
    /// workflow therefore has no reviewer at all, which is the honest answer: nobody reviewed it
    /// before the person who approved it.
    ///
    /// Every role is a list because the block is one row per person, and a policy can name several
    /// intermediate approvers. A role whose step has not happened yet comes back empty and its row
    /// reads N/A rather than borrowing somebody else's name.
    /// </summary>
    // Turns the Parties CTE of a signatory query into rows: who each person is, their designation
    // and their e-signature. Shared by the Document and the Request signatory lookups.
    private const string SignatoryProjectionSql = @"
            SELECT p.Role, p.Position, emp.FullName, emp.Designation, emp.UserRole, emp.SignatureURL, p.ActedAt
            FROM Parties p
            LEFT JOIN LATERAL (
                SELECT LTRIM(RTRIM(COALESCE(e.firstname,'') || ' ' || COALESCE(e.midname,'') || ' ' || COALESCE(e.lastname,''))) AS FullName,
                       desig.name AS Designation,
                       urole.name AS UserRole,
                       es.SignatureURL
                FROM tblEmployee e
                LEFT JOIN LATERAL (
                    SELECT j.dsgid, j.roleid FROM public.tblempjobprofile j
                    WHERE j.empid = e.empid AND j.Active IS NOT FALSE
                    ORDER BY (j.CompanyId = @CompanyId) DESC, j.jobprofileid DESC LIMIT 1
                ) ejp ON TRUE
                LEFT JOIN public.tblsetupsdetail desig ON desig.sdlid = ejp.dsgid
                LEFT JOIN public.tblsetupsdetail urole ON urole.sdlid = ejp.roleid
                LEFT JOIN LATERAL (
                    SELECT sg.SignatureURL FROM ESignatures sg
                    WHERE TRIM(sg.UserId) = TRIM(e.empCode) AND sg.IsActive = TRUE AND sg.IsDeleted = FALSE
                    ORDER BY (sg.CompanyId = @CompanyId) DESC, sg.Id DESC LIMIT 1
                ) es ON TRUE
                -- Prefer this company's record, but do not require it: a person can work in one
                -- company's DMS while their HR record sits under another group entity, and
                -- requiring a match lost them from the block entirely.
                WHERE TRIM(e.empCode) = p.EmpCode
                ORDER BY (e.CompanyId = @CompanyId) DESC, e.empid DESC
                LIMIT 1
            ) emp ON TRUE
            ORDER BY p.Role, p.Position;";

    private async Task<Dictionary<string, List<Signatory>>> ResolveDocumentSignatoriesAsync(
        int companyId, int documentId, int? executionId, DateTime? versionFrom, DateTime? versionTo,
        IDbTransaction? transaction = null)
    {
        // Pick the parties first, then look up only those people. Building the employee
        // projection first and filtering afterwards meant touching every employee in the company
        // for one document, which timed out and sent the caller the unmerged file instead.
        var rows = (await _common.QueryAsync<dynamic>(@"
            -- Position counted over EVERY step of the round, not just the ones that approved so far: the final approver is
            -- the workflow's last step, so while it is still waiting the people who have approved are reviewers, not
            -- the approver.
            WITH AllSteps AS (
                SELECT wes.AssignedUserId, wes.ActionAt, wes.Decision,
                       ROW_NUMBER() OVER (ORDER BY wes.StepOrder DESC, wes.Id DESC) AS FromLast,
                       ROW_NUMBER() OVER (ORDER BY wes.StepOrder ASC, wes.Id ASC) AS Position
                FROM WorkflowExecutionSteps wes
                JOIN WorkflowExecutions we ON we.Id = wes.WorkflowExecutionId AND we.CompanyId = wes.CompanyId
                WHERE we.CompanyId = @CompanyId AND we.EntityType = 'Document' AND we.EntityId = @DocumentId
                  AND we.Id = COALESCE(@ExecutionId::int, -1)
            ),
            Steps AS (
                SELECT * FROM AllSteps WHERE Decision = 'Approved' AND ActionAt IS NOT NULL
            ),
            -- Whoever raised the Revision Request this version came from. Absent for the first
            -- version of a document, where the writer is simply the document's creator.
            RevisionRequest AS (
                SELECT r.CreatedBy, r.CreatedAt
                FROM DocumentRequests r
                WHERE r.CompanyId = @CompanyId AND r.ParentDocumentId = @DocumentId
                  AND COALESCE(r.IsDeleted, FALSE) = FALSE
                  AND @VersionFrom::timestamp IS NOT NULL AND r.CreatedAt <= @VersionFrom::timestamp
                ORDER BY r.Id DESC LIMIT 1
            ),
            Parties AS (
                SELECT 'Writer' AS Role, 1 AS Position,
                       TRIM(COALESCE((SELECT rr.CreatedBy FROM RevisionRequest rr), d.CreatedBy)) AS EmpCode,
                       -- When it was written. A document that was sent back (reverted) and then modified is written again, so the time moves on:
                       --  (1) it has been modified and sent for approval again -- the version being shown is the one made at that re-submission, because the
                       --      version before it was archived as 'Reverted': the time is when this version was made;
                       --  (2) it was sent back and is being worked on (still the same version, back in Draft): when it was sent back, or when its content
                       --      was last saved, whichever is later.
                       -- Otherwise the time it was first written: the Revision Request that started this version, or the document's first entry.
                       COALESCE(
                           CASE WHEN @VersionFrom::timestamp IS NOT NULL AND EXISTS (
                                   SELECT 1 FROM DocumentVersions pv
                                   WHERE pv.DocumentId = d.Id AND pv.CompanyId = d.CompanyId AND COALESCE(pv.IsDeleted, FALSE) = FALSE
                                     AND pv.Id = (SELECT MAX(p2.Id) FROM DocumentVersions p2
                                                  WHERE p2.DocumentId = d.Id AND p2.CompanyId = d.CompanyId AND COALESCE(p2.IsDeleted, FALSE) = FALSE
                                                    AND p2.CreatedAt < @VersionFrom::timestamp)
                                     AND pv.ArchiveReason = 'Reverted')
                                THEN @VersionFrom::timestamp END,
                           (SELECT GREATEST(h.ChangedAt, COALESCE((SELECT v.LastModifiedAt FROM DocumentVersions v
                                                                    WHERE v.DocumentId = d.Id AND v.CompanyId = d.CompanyId AND COALESCE(v.IsDeleted, FALSE) = FALSE
                                                                      AND v.CreatedAt = @VersionFrom::timestamp
                                                                    ORDER BY v.Id DESC LIMIT 1), h.ChangedAt))
                            FROM DocumentStateHistory h JOIN DocumentStates ds ON ds.Id = h.ToStateId
                            WHERE h.DocumentId = d.Id AND h.CompanyId = d.CompanyId AND ds.Code = 'DRAFT'
                              AND @VersionFrom::timestamp IS NOT NULL AND h.ChangedAt >= @VersionFrom::timestamp
                              AND EXISTS (SELECT 1 FROM DocumentStateHistory p JOIN DocumentStates ps ON ps.Id = p.ToStateId
                                          WHERE p.DocumentId = d.Id AND p.CompanyId = d.CompanyId AND ps.Code = 'PENDING_APPROVAL'
                                            AND p.ChangedAt >= @VersionFrom::timestamp AND p.ChangedAt < h.ChangedAt)
                            ORDER BY h.ChangedAt DESC LIMIT 1),
                           (SELECT rr.CreatedAt FROM RevisionRequest rr),
                           (SELECT MIN(h.ChangedAt) FROM DocumentStateHistory h
                             WHERE h.DocumentId = d.Id AND h.CompanyId = d.CompanyId)) AS ActedAt
                FROM Documents d
                WHERE d.Id = @DocumentId AND d.CompanyId = @CompanyId

                UNION ALL
                -- Everyone except the last to act: the intermediate approvers. A workflow of a single step has one person doing
                -- both, so they are named under Reviewed By as well as Approved By.
                SELECT 'Reviewer', s.Position::int, TRIM(s.AssignedUserId), s.ActionAt
                FROM Steps s WHERE s.FromLast > 1 OR (s.Position = 1 AND s.FromLast = 1)

                UNION ALL
                -- The last to act: the final approver.
                SELECT 'Approver', 1, TRIM(s.AssignedUserId), s.ActionAt
                FROM Steps s WHERE s.FromLast = 1

                UNION ALL
                SELECT 'Authorizer', 1, TRIM(h.ChangedBy), h.ChangedAt
                FROM (
                    SELECT dsh.ChangedBy, dsh.ChangedAt
                    FROM DocumentStateHistory dsh
                    JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                    WHERE dsh.DocumentId = @DocumentId AND dsh.CompanyId = @CompanyId AND ds.Code = 'EFFECTIVE'
                      -- Only an authorization that belongs to the version being shown: a document
                      -- under revision was authorized once already, for the PREVIOUS version.
                      AND @VersionFrom::timestamp IS NOT NULL AND dsh.ChangedAt >= @VersionFrom::timestamp
                      AND (@VersionTo::timestamp IS NULL OR dsh.ChangedAt < @VersionTo::timestamp)
                    ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                ) h
            )
            " + SignatoryProjectionSql,
            new { CompanyId = companyId, DocumentId = documentId, ExecutionId = executionId, VersionFrom = versionFrom, VersionTo = versionTo },
            transaction)).ToList();

        var signatories = new Dictionary<string, List<Signatory>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var role = Convert.ToString(row.role);
            if (string.IsNullOrWhiteSpace(role)) continue;

            if (!signatories.TryGetValue(role, out List<Signatory> list))
            {
                list = new List<Signatory>();
                signatories[role] = list;
            }

            list.Add(new Signatory
            {
                Name = Convert.ToString(row.fullname) ?? string.Empty,
                Designation = Convert.ToString(row.designation) ?? string.Empty,
                Role = Convert.ToString(row.userrole) ?? string.Empty,
                SignatureUrl = row.signatureurl as string,
                Date = row.actedat as DateTime?,
            });
        }

        return signatories;
    }

    /// <summary>
    /// The same Written / Reviewed / Approved / Authorized lines, for a Request still under
    /// review. Written By is whoever raised the Request; Reviewed By and Approved By come from the
    /// latest approval round of the Request's own workflow; there is no authorization at this
    /// stage, so that line reads N/A. Without this a downloaded Request template carried the raw
    /// {{WritersName}} placeholders, because only a finalized Document supplied any signatories.
    /// </summary>
    public async Task<Dictionary<string, List<Signatory>>> ResolveRequestSignatoriesAsync(
        int companyId, int requestId)
    {
        var rows = (await _common.QueryAsync<dynamic>(@"
            -- Position counted over EVERY step of the round, not just the ones that approved so far: the final approver is
            -- the workflow's last step, so while it is still waiting the people who have approved are reviewers, not
            -- the approver.
            WITH AllSteps AS (
                SELECT wes.AssignedUserId, wes.ActionAt, wes.Decision,
                       ROW_NUMBER() OVER (ORDER BY wes.StepOrder DESC, wes.Id DESC) AS FromLast,
                       ROW_NUMBER() OVER (ORDER BY wes.StepOrder ASC, wes.Id ASC) AS Position
                FROM WorkflowExecutionSteps wes
                JOIN WorkflowExecutions we ON we.Id = wes.WorkflowExecutionId AND we.CompanyId = wes.CompanyId
                WHERE we.CompanyId = @CompanyId AND we.EntityType = 'Request' AND we.EntityId = @RequestId
                  -- Latest approval round only: a request sent back for rework starts a new one.
                  AND we.Id = (SELECT MAX(x.Id) FROM WorkflowExecutions x
                               WHERE x.CompanyId = @CompanyId AND x.EntityType = 'Request' AND x.EntityId = @RequestId)
            ),
            Steps AS (
                SELECT * FROM AllSteps WHERE Decision = 'Approved' AND ActionAt IS NOT NULL
            ),
            Parties AS (
                SELECT 'Writer' AS Role, 1 AS Position, TRIM(r.CreatedBy) AS EmpCode, r.CreatedAt AS ActedAt
                FROM DocumentRequests r
                WHERE r.Id = @RequestId AND r.CompanyId = @CompanyId

                UNION ALL
                SELECT 'Reviewer', s.Position::int, TRIM(s.AssignedUserId), s.ActionAt
                FROM Steps s WHERE s.FromLast > 1 OR (s.Position = 1 AND s.FromLast = 1)

                UNION ALL
                SELECT 'Approver', 1, TRIM(s.AssignedUserId), s.ActionAt
                FROM Steps s WHERE s.FromLast = 1
            )
" + SignatoryProjectionSql,
            new { CompanyId = companyId, RequestId = requestId })).ToList();

        var signatories = new Dictionary<string, List<Signatory>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var role = Convert.ToString(row.role);
            if (string.IsNullOrWhiteSpace(role)) continue;

            if (!signatories.TryGetValue(role, out List<Signatory> list))
            {
                list = new List<Signatory>();
                signatories[role] = list;
            }

            list.Add(new Signatory
            {
                Name = Convert.ToString(row.fullname) ?? string.Empty,
                Designation = Convert.ToString(row.designation) ?? string.Empty,
                Role = Convert.ToString(row.userrole) ?? string.Empty,
                SignatureUrl = row.signatureurl as string,
                Date = row.actedat as DateTime?,
            });
        }

        return signatories;
    }

    /// <summary>
    /// Fills the Written By / Reviewed By / Approved By / Authorized By block. Does nothing on a
    /// template without one, so it is safe to run alongside PopulateSignatureBlock, which handles
    /// the older repeating-row layout.
    ///
    /// One row per person: a line whose role has several people (intermediate approvers) has its
    /// template row cloned for each, and a line with nobody keeps its single row reading N/A.
    /// </summary>
    private void PopulateRoleSignatureBlock(
        OpenXmlPart ownerPart, OpenXmlElement container,
        Dictionary<string, List<Signatory>> signatories, ref uint drawingId)
    {
        // Role in the data, and the placeholder stems that role's row uses. The
        // Authorizer carries two name spellings because the template misspells one of them.
        var lines = new[]
        {
            (Role: "Writer",     Names: new[] { "WritersName", "WriterName" },        Designation: "WritersDesignation",    RoleCell: "WritersRole",    Signature: "WriterSignature"),
            (Role: "Reviewer",   Names: new[] { "ReviewerName" },                     Designation: "ReviewerDesignation",   RoleCell: "ReviewerRole",   Signature: "ReviewerSignature"),
            (Role: "Approver",   Names: new[] { "ApproverName" },                     Designation: "ApproverDesignation",   RoleCell: "ApproverRole",   Signature: "ApproverSignature"),
            (Role: "Authorizer", Names: new[] { "AuthroizerName", "AuthorizerName" }, Designation: "AuthorizerDesignation", RoleCell: "AuthorizerRole", Signature: "AuthorizerSignature"),
        };

        foreach (var line in lines)
        {
            // The row is found by its placeholders, not by the words of its label: a label typed with a non-breaking space
            // was not recognised, and a table in the content that also says "Approved By" was taken for the signature row --
            // either way the block printed the raw {{ApproverName}}. Innermost rows only (the block may sit inside a box).
            // Every such row: a template may carry the block more than once.
            var templateRows = container.Descendants<TableRow>().Where(r =>
                !r.Descendants<TableRow>().Any()
                && line.Names.Append(line.RoleCell).Append(line.Designation).Any(stem => ContainsPlaceholder(r, "{{" + stem + "}}")))
                .ToList();

            signatories.TryGetValue(line.Role, out var people);

            foreach (var templateRow in templateRows)
            {
                // Nobody yet: leave the single row in place, reading N/A across.
                if (people == null || people.Count == 0)
                {
                    FillSignatureRow(ownerPart, templateRow, line.Names, line.Designation, line.RoleCell, line.Signature, null, ref drawingId);
                    continue;
                }

                // One row per person: clone the template row for each, then drop the template itself.
                foreach (var person in people)
                {
                    var row = (TableRow)templateRow.CloneNode(true);
                    FillSignatureRow(ownerPart, row, line.Names, line.Designation, line.RoleCell, line.Signature, person, ref drawingId);
                    templateRow.InsertBeforeSelf(row);
                }

                templateRow.Remove();
            }
        }
    }

    /// <summary>Writes one person (or N/A throughout) into one row of the signature block.</summary>
    private void FillSignatureRow(
        OpenXmlPart ownerPart, TableRow row,
        string[] nameStems, string designationStem, string roleStem, string signatureStem,
        Signatory? who, ref uint drawingId)
    {
        foreach (var stem in nameStems)
            ReplacePlaceholderText(row, "{{" + stem + "}}", OrNotApplicable(who?.Name));

        // Current templates show the person's Role and have no Signature column; older ones still carry
        // the Designation / Signature placeholders, which keep being filled.
        ReplacePlaceholderText(row, "{{" + designationStem + "}}", OrNotApplicable(who?.Designation));
        ReplacePlaceholderText(row, "{{" + roleStem + "}}", OrNotApplicable(who?.Role));

        // Every line spells the date the same way, so it is written inside this row only.
        ReplacePlaceholderText(row, "{{ApprovalDate}}",
            who?.Date.HasValue == true ? FormatMergeDate(who.Date!.Value) : SignatureCellWhenEmpty);

        // No Signature column in the template -- nothing to insert, nothing to log.
        if (!ContainsPlaceholder(row, "{{" + signatureStem + "}}"))
            return;

        byte[]? signatureData = null;
        string? signaturePath = null;

        if (!string.IsNullOrWhiteSpace(who?.SignatureUrl))
        {
            signaturePath = DmsPaths.WebRootCombine(
                who!.SignatureUrl!.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(signaturePath))
                signatureData = File.ReadAllBytes(signaturePath);
        }

        if (signatureData is { Length: > 0 })
        {
            if (InsertSignatureImage(ownerPart, row, "{{" + signatureStem + "}}", signatureData, who!.SignatureUrl, drawingId))
                drawingId++;
        }
        else
        {
            if (who != null && !string.IsNullOrWhiteSpace(who.Name))
                _logger.LogWarning(
                    "MergeDocumentTemplateAsync: no signature image for {Name} -- SignatureURL={SignatureUrl}, ResolvedPath={SignaturePath}. Leaving the cell as N/A.",
                    who.Name, who.SignatureUrl, signaturePath);

            ReplacePlaceholderText(row, "{{" + signatureStem + "}}", SignatureCellWhenEmpty);
        }
    }

    private void PopulateSignatureBlock(OpenXmlPart ownerPart, OpenXmlElement container, List<dynamic> approvers, ref uint drawingId)
    {
        // The fixed Written/Reviewed/Approved/Authorized block also uses {{ApproverRole}} (its Approved By
        // line shows the person's role) -- that layout is filled by PopulateRoleSignatureBlock instead.
        if (container.Descendants<TableRow>().Any(r => ContainsPlaceholder(r, "{{WritersName}}")))
            return;

        var templateRow = container.Descendants<TableRow>()
            .FirstOrDefault(r => ContainsPlaceholder(r, "{{ApproverRole}}"));

        if (templateRow == null)
            return; // This container doesn't have a signature block row -- nothing to populate.

        if (approvers.Count == 0)
        {
            templateRow.Remove();
            return;
        }

        foreach (var approver in approvers)
        {
            var row = (TableRow)templateRow.CloneNode(true);

            ReplacePlaceholderText(row, "{{ApproverRole}}", Convert.ToString(approver.approverrole) ?? "");
            ReplacePlaceholderText(row, "{{ApproverName}}", Convert.ToString(approver.approvername) ?? "");
            ReplacePlaceholderText(row, "{{ApproverDesignation}}", Convert.ToString(approver.approverdesignation) ?? "");

            bool actioned = approver.decision != null && approver.actionat != null;
            ReplacePlaceholderText(row, "{{ApprovalDate}}", actioned ? FormatMergeDate((object)approver.actionat) : "");

            // Signatures are stored as a file on disk (ESignatureComponent), not as bytes in the
            // database -- read it from wwwroot the same way DMSDocumentController resolves any
            // other uploaded file URL. Missing/unreadable file is treated the same as "no
            // signature on file yet": leave the cell blank rather than failing the whole merge.
            byte[]? signatureData = null;
            string? signatureUrl = approver.signatureurl as string;
            string? signaturePath = null;
            if (!string.IsNullOrWhiteSpace(signatureUrl))
            {
                signaturePath = DmsPaths.WebRootCombine(
                    signatureUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(signaturePath))
                    signatureData = File.ReadAllBytes(signaturePath);
            }

            if (signatureData != null && signatureData.Length > 0)
            {
                string? approverNameForLog = Convert.ToString(approver.approvername);
                _logger.LogInformation("MergeDocumentTemplateAsync: inserting signature image for approver {ApproverName} from {SignaturePath} ({ByteCount} bytes).",
                    approverNameForLog, signaturePath, signatureData.Length);

                bool inserted = InsertSignatureImage(ownerPart, row, "{{ApproverSignature}}", signatureData, signatureUrl, drawingId++);

                if (inserted)
                    _logger.LogInformation("MergeDocumentTemplateAsync: signature image inserted successfully for approver {ApproverName}.", approverNameForLog);
                else
                    _logger.LogWarning("MergeDocumentTemplateAsync: found signature file {SignaturePath} for approver {ApproverName} but no {{{{ApproverSignature}}}} paragraph was found in this row -- leaving cell as-is.", signaturePath, approverNameForLog);
            }
            else
            {
                bool fileFound = signaturePath != null && File.Exists(signaturePath);
                _logger.LogWarning("MergeDocumentTemplateAsync: no signature image for approver {ApproverName} (RawAssignedUserId={RawAssignedUserId}) -- SignatureURL={SignatureUrl}, ResolvedPath={SignaturePath}, FileExists={FileExists}. Leaving signature cell blank.",
                    (string?)Convert.ToString(approver.approvername), (string?)Convert.ToString(approver.rawassigneduserid), signatureUrl, signaturePath, fileFound);
                ReplacePlaceholderText(row, "{{ApproverSignature}}", ""); // No signature on file yet -- leave blank.
            }

            templateRow.InsertBeforeSelf(row);
        }

        templateRow.Remove();
    }

    // A document carries its status as a watermark across every page once it has been actioned,
    // so a printed or forwarded copy still says what state it was downloaded in. Only these
    // states get one -- an untouched draft or in-flight document is deliberately left unmarked.
    //
    // EFFECTIVE maps to "AUTHORIZED" because authorisation is what produces it: authorising a
    // document moves it straight to EFFECTIVE (see AuthorizeDocumentPostTrainingAsync ->
    // MakeDocumentEffectiveAsync), so the AUTHORIZED state is never actually rested in. Mapping
    // only the literal AUTHORIZED code would mean the watermark never appeared for an authorised
    // document.
    //
    // OBSOLETE and REVISED are the two states a reader most needs warning about -- both mean the
    // copy in their hands is no longer the one in force. They previously fell through to null,
    // so a retired document downloaded with no watermark at all, or (when it had been authorized
    // before being retired) still carrying "AUTHORIZED".
    private static string? ResolveWatermarkText(string? stateCode, bool isReverted) => stateCode?.Trim().ToUpperInvariant() switch
    {
        // TRAINING_PENDING and AUTHORIZATION_PENDING are both PAST the approval chain: a document
        // only reaches them once every configured approver has acted (HandlePostApprovalAsync runs
        // when no next step remains). They were previously unmarked, which is how an in-flight
        // draft looks -- so a fully approved document awaiting training or authorization printed
        // as though nobody had signed it off.
        "APPROVED" or "TRAINING_PENDING" or "AUTHORIZATION_PENDING" => "APPROVED",
        "REJECTED" => "REJECTED",
        "OBSOLETE" => "OBSOLETED",
        "REVISED" => "REVISED",
        "AUTHORIZED" or "EFFECTIVE" => "AUTHORIZED",
        // A plain draft stays unmarked; only one sent back for rework is called out.
        "DRAFT" when isReverted => "REVERTED",
        _ => null
    };

    // Word renders a watermark as a VML WordArt shape anchored in the page header -- that is what
    // puts it behind the body text on every page rather than inline at one position. It therefore
    // goes into each header part the template defines (default/first/even are separate parts, and
    // a shape in only one of them would leave the other pages unmarked).
    private static void ApplyStatusWatermark(MainDocumentPart mainPart, string? watermarkText)
    {
        if (string.IsNullOrEmpty(watermarkText))
            return;

        var headers = mainPart.HeaderParts.ToList();

        // A template with no header at all still needs somewhere to anchor the shape.
        if (headers.Count == 0)
        {
            var headerPart = mainPart.AddNewPart<HeaderPart>();
            headerPart.Header = new Header();
            var headerId = mainPart.GetIdOfPart(headerPart);

            foreach (var sectPr in mainPart.Document.Body!.Elements<SectionProperties>())
                sectPr.PrependChild(new HeaderReference { Type = HeaderFooterValues.Default, Id = headerId });

            headers.Add(headerPart);
        }

        foreach (var headerPart in headers)
        {
            var header = headerPart.Header ??= new Header();

            // Re-downloading a document re-opens the pristine template file, so there is never an
            // existing watermark to collide with -- but this keeps the method safe to call twice.
            if (header.Descendants<Paragraph>().Any(par => par.InnerXml.Contains(WatermarkShapeId, StringComparison.Ordinal)))
                continue;

            var run = new Run();
            run.InnerXml = BuildWatermarkPictXml(watermarkText);
            header.AppendChild(new Paragraph(run));
            headerPart.Header.Save();
        }
    }

    private const string WatermarkShapeId = "DmsStatusWatermark";

    // Attribute values are single-quoted throughout: XML accepts either, and it keeps this
    // readable in a C# verbatim string without doubling every quote.
    private static string BuildWatermarkPictXml(string text) =>
        $@"<w:pict xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'
                  xmlns:v='urn:schemas-microsoft-com:vml'
                  xmlns:o='urn:schemas-microsoft-com:office:office'>
            <v:shapetype id='_x0000_t136' coordsize='21600,21600' o:spt='136' adj='10800' path='m@7,0l@8,0m@5,21600l@6,21600e'>
                <v:formulas>
                    <v:f eqn='sum #0 0 10800' /><v:f eqn='prod #0 2 1' /><v:f eqn='sum 21600 0 @1' />
                    <v:f eqn='sum 0 0 @2' /><v:f eqn='sum 21600 0 @3' /><v:f eqn='if @0 @3 0' />
                    <v:f eqn='if @0 21600 @1' /><v:f eqn='if @0 0 @2' /><v:f eqn='if @0 @4 21600' />
                    <v:f eqn='mid @5 @6' /><v:f eqn='mid @8 @5' /><v:f eqn='mid @7 @8' />
                    <v:f eqn='mid @6 @7' /><v:f eqn='sum @6 0 @5' />
                </v:formulas>
                <v:path textpathok='t' o:connecttype='custom' o:connectlocs='@9,0;@10,10800;@11,21600;@12,10800' o:connectangles='270,180,90,0' />
                <v:textpath on='t' fitshape='t' />
                <v:handles><v:h position='#0,bottomRight' xrange='6629,14971' /></v:handles>
            </v:shapetype>
            <v:shape id='{WatermarkShapeId}' o:spid='_x0000_s2049' type='#_x0000_t136'
                     style='position:absolute;margin-left:0;margin-top:0;width:468pt;height:234pt;rotation:315;z-index:-251654144;mso-position-horizontal:center;mso-position-horizontal-relative:margin;mso-position-vertical:center;mso-position-vertical-relative:margin'
                     fillcolor='#d3d3d3' stroked='f'>
                <v:textpath style='font-family:Calibri;font-size:1pt' string='{text}' />
            </v:shape>
        </w:pict>";

    // Matches what the screens show (CustomDateFormatPipe): "Sep 15, 2026 09:55:33" for a value
    // that carries a time, "Sep 15, 2026" for a plain date -- so a merged Word document reads the
    // same as the grid the user came from.
    //
    // Npgsql maps a Postgres `date` column to System.DateOnly (not DateTime) when read into a
    // dynamic row, and DateOnly doesn't implement IConvertible -- Convert.ToDateTime(object)
    // throws InvalidCastException on it. `timestamp`/`timestamptz` columns still come back as
    // DateTime as usual. Handles both rather than assuming which one a given column actually is;
    // that distinction is also what decides whether a time is appended, since printing
    // "00:00:00" for a date-only column would be inventing precision it never had.
    private const string MergeDateFormat = "MMM dd, yyyy";
    private const string MergeDateTimeFormat = "MMM dd, yyyy HH:mm:ss";

    private static string FormatMergeDate(object? value) => value switch
    {
        null => "",
        DateOnly d => d.ToString(MergeDateFormat, CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString(MergeDateTimeFormat, CultureInfo.InvariantCulture),
        _ => Convert.ToDateTime(value).ToString(MergeDateTimeFormat, CultureInfo.InvariantCulture)
    };

    // Signature images have no FileType column of their own -- the saved file's extension
    // (from ESignatureComponent.SaveSignatureFile) is the source of truth for its format.
    private static string GetSignatureImageContentType(string? signatureUrl) => Path.GetExtension(signatureUrl)?.TrimStart('.').Trim().ToLower() switch
    {
        "jpg" or "jpeg" => "image/jpeg",
        "bmp" => "image/bmp",
        "gif" => "image/gif",
        _ => "image/png"
    };

    // Replaces the {{ApproverSignature}} placeholder with an embedded signature image.
    // Returns false if the placeholder wasn't found in this container (nothing was inserted).
    // ownerPart MUST be the specific part (MainDocumentPart, or the exact HeaderPart/FooterPart)
    // that actually owns `container` -- every part has its own separate relationship id space in
    // the OOXML package, so an image added via the wrong part produces a relationship id the
    // owning part's XML can't resolve. Word then renders nothing, with no error at all.
    private static bool InsertSignatureImage(OpenXmlPart ownerPart, OpenXmlElement container, string placeholder, byte[] imageBytes, string? signatureUrl, uint drawingId)
    {
        var signaturePattern = PlaceholderPattern(placeholder);
        var paragraph = container.Descendants<Paragraph>()
            .FirstOrDefault(p => signaturePattern.IsMatch(
                string.Concat(p.Descendants<Text>().Select(t => t.Text))));

        if (paragraph == null)
            return false;

        // Can't reuse ReplacePlaceholderText here -- it clears text by walking
        // root.Descendants<Paragraph>(), which is empty when root is already the target
        // paragraph itself (a Paragraph can't contain a nested Paragraph), so it would be a
        // silent no-op and leave the literal "{{ApproverSignature}}" text behind. Clear the
        // paragraph's own runs directly instead, keeping the first run's formatting.
        var existingFormatting = paragraph.Elements<Run>().FirstOrDefault()?.RunProperties?.CloneNode(true) as RunProperties;
        foreach (var oldRun in paragraph.Elements<Run>().ToList())
            oldRun.Remove();

        var run = new Run();
        if (existingFormatting != null)
            run.RunProperties = existingFormatting;
        paragraph.AppendChild(run);

        // Generic AddNewPart<T> (rather than the type-specific AddImagePart(ImagePartType)
        // convenience method) since ownerPart's static type here is the common OpenXmlPart base
        // -- it works identically whether ownerPart is the MainDocumentPart, a HeaderPart, or a
        // FooterPart, all of which derive from OpenXmlPartContainer.
        var imagePart = ownerPart.AddNewPart<ImagePart>(GetSignatureImageContentType(signatureUrl));
        using (var ms = new MemoryStream(imageBytes))
            imagePart.FeedData(ms);

        string relationshipId = ownerPart.GetIdOfPart(imagePart);

        const long emuPerPixelAt96Dpi = 9525;
        const int widthPx = 120;
        const int heightPx = 50;

        var drawing = new Drawing(
            new DW.Inline(
                new DW.Extent { Cx = widthPx * emuPerPixelAt96Dpi, Cy = heightPx * emuPerPixelAt96Dpi },
                new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                new DW.DocProperties { Id = drawingId, Name = "Signature" + drawingId },
                new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(
                    new A.GraphicData(
                        new PIC.Picture(
                            new PIC.NonVisualPictureProperties(
                                new PIC.NonVisualDrawingProperties { Id = drawingId, Name = "Signature" + drawingId },
                                new PIC.NonVisualPictureDrawingProperties()),
                            new PIC.BlipFill(
                                new A.Blip { Embed = relationshipId },
                                new A.Stretch(new A.FillRectangle())),
                            new PIC.ShapeProperties(
                                new A.Transform2D(
                                    new A.Offset { X = 0L, Y = 0L },
                                    new A.Extents { Cx = widthPx * emuPerPixelAt96Dpi, Cy = heightPx * emuPerPixelAt96Dpi }),
                                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })
                        )
                    )
                    { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }
                )
            )
            {
                DistanceFromTop = 0U,
                DistanceFromBottom = 0U,
                DistanceFromLeft = 0U,
                DistanceFromRight = 0U
            }
        );

        run.AppendChild(drawing);
        return true;
    }

    // enforceRequired=false is used by SaveDocumentAsDraftAsync -- values are still saved as
    // given, just without rejecting the whole save over a still-missing mandatory attribute.
    private async Task ValidateAndSaveAttributesAsync(SubmitDocument input, dynamic documentInfo, IDbTransaction transaction, bool enforceRequired = true)
    {
        //-------------------------------------------------
        // 1️⃣ Load Active Attributes
        //-------------------------------------------------
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        var clientIp = _clientContextService.GetClientIP();
        var prefix = _utilities.GetPrefix(clientIp);
        //var userId = _utilities.GetUserid(prefix);
        int CompanyId = int.Parse(_CompanyId);
        var empId = _utilities.GetEmpid(clientIp);
        var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

        var attributes = await _common.QueryAsync<dynamic>(@"
                SELECT *
                FROM DocumentAttributes
                WHERE CompanyId = @CompanyId
                AND DocumentTypeCode = @DocumentTypeCode
                AND IsActive = TRUE
                AND IsDeleted = FALSE;",
            new
            {
                CompanyId,
                DocumentTypeCode = documentInfo.documenttypecode
            }, transaction);

        foreach (var attr in attributes)
        {
            var submitted = input.Attributes
                .FirstOrDefault(x => x.DocumentAttributeId == attr.id);

            bool isMandatory = attr.ismandatory;

            //-------------------------------------------------
            // 2️⃣ Check Scoped Mandatory: a level left blank on the setting means all of it
            //-------------------------------------------------

            var scopedMandatory = await _common.ExecuteScalarAsync<bool?>(@"
                SELECT TRUE
                FROM AttributeMandatoryScopes
                WHERE CompanyId = @CompanyId
                AND DocumentAttributeId = @AttributeId
                AND (COALESCE(DivisionCode, '') = '' OR DivisionCode = @DivisionCode)
                AND (COALESCE(DepartmentCode, '') = '' OR DepartmentCode = @DepartmentCode)
                AND (COALESCE(SubDepartmentCode, '') = '' OR SubDepartmentCode = @SubDepartmentCode)
                AND (COALESCE(BusinessDomainCode, '') = '' OR BusinessDomainCode = @BusinessDomainCode)
                AND IsMandatory = TRUE
                AND IsActive = TRUE
                AND IsDeleted = FALSE
                LIMIT 1;",
            new
            {
                CompanyId,
                AttributeId = attr.id,
                DivisionCode = documentInfo.divisioncode,
                DepartmentCode = documentInfo.departmentcode,
                SubDepartmentCode = documentInfo.subdepartmentcode,
                BusinessDomainCode = documentInfo.businessdomaincode
            }, transaction);

            if (scopedMandatory == true)
                isMandatory = true;

            //-------------------------------------------------
            // 3️⃣ Mandatory Validation
            //-------------------------------------------------

            if (enforceRequired && isMandatory)
            {
                if (submitted == null ||
                    (submitted.ValueText == null &&
                     submitted.ValueNumber == null &&
                     submitted.ValueDate == null &&
                     submitted.ValueBoolean == null))
                {
                    throw new Exception(
                        $"Attribute '{attr.controllabel}' is mandatory.");
                }
            }

            //-------------------------------------------------
            // 4️⃣ Insert / Update Value
            //-------------------------------------------------

            if (submitted != null)
            {
                await _common.ExecuteAsync(@"
                    INSERT INTO DocumentAttributeValues
                    (CompanyId, DocumentId, DocumentAttributeId,
                     ValueText, ValueNumber, ValueDate, ValueBoolean,
                     CreatedBy)
                    VALUES
                    (@CompanyId, @DocumentId, @AttributeId,
                     @ValueText, @ValueNumber, @ValueDate, @ValueBoolean,
                     @empCode)
                    ON CONFLICT (CompanyId, DocumentId, DocumentAttributeId)
                    DO UPDATE SET
                        ValueText = EXCLUDED.ValueText,
                        ValueNumber = EXCLUDED.ValueNumber,
                        ValueDate = EXCLUDED.ValueDate,
                        ValueBoolean = EXCLUDED.ValueBoolean;",
                new
                {
                    CompanyId,
                    input.DocumentId,
                    AttributeId = submitted.DocumentAttributeId,
                    submitted.ValueText,
                    submitted.ValueNumber,
                    submitted.ValueDate,
                    submitted.ValueBoolean,
                    empCode
                }, transaction);
            }
        }
    }

    // enforceRequired=false is used by SaveDocumentAsDraftAsync -- whatever trainees were already
    // picked are still saved, just without rejecting the save over none being picked yet.
    private async Task ValidateAndSaveTrainingUsersAsync(List<TraningUsers> TrainingUsers, int documentId, dynamic documentInfo, int companyId, string empCode, IDbTransaction transaction, bool enforceRequired = true)
    {
        // 1. Check if Training is required for this DocumentType
        var tp = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT TrainingRequired
            FROM TrainingPolicies
            WHERE CompanyId = @CompanyId
              AND DocumentTypeCode = @DocTypeCode
              AND IsActive = TRUE;",
            new { CompanyId = companyId, DocTypeCode = (string)documentInfo.documenttypecode }, transaction);

        bool requiresTraining = tp != null && tp.trainingrequired == true;

        if (requiresTraining)
        {
            // UC Requirement: Users must be attached if Training = True
            // Note: Ensure your 'SubmitDocument' DTO contains: public List<string>? TrainingUserIds { get; set; }
            if (enforceRequired && (TrainingUsers == null || TrainingUsers.Count == 0))
                throw new CustomException("Training is required for this document type. Please select users for training.", 400);

            if (TrainingUsers == null || TrainingUsers.Count == 0)
                return;

            // Clear any existing training users (useful in case of rework/resubmission)
            await _common.ExecuteAsync(@"
                DELETE FROM DocumentUserTraining 
                WHERE DocumentId = @DocumentId 
                  AND CompanyId = @CompanyId;",
                new { DocumentId = documentId, CompanyId = companyId }, transaction);

            // Insert new explicitly attached training users
            foreach (var uid in TrainingUsers)
            {
                await _common.ExecuteAsync(@"
                    INSERT INTO DocumentUserTraining
                    (CompanyId, DocumentId, EmployeeCode, TrainingMode, TrainingStatus, TrainingProofURL, AssessmentScore, ValidationStatus, ReadyForAuthorization, IsActive, IsDeleted, CreatedAt, CreatedBy, LastModifiedAt, LastModifiedBy)
                    VALUES
                    (@CompanyId, @DocumentId, @EmployeeCode, @TrainingMode, 0, '', 0, 0, FALSE, TRUE, FALSE, NOW(), @UserId, NOW(), @UserId);",
                new { CompanyId = companyId, DocumentId = documentId, EmployeeCode = uid.EmployeeCode, TrainingMode = uid.TrainingMode, UserId = empCode }, transaction);
            }
        }
    }

    public async Task PromoteVersionAfterReworkAsync(int companyId, int documentId, string empCode, IDbTransaction transaction)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            //var clientIp = _clientContextService.GetClientIP();
            //var prefix = _utilities.GetPrefix(clientIp);
            //var userId = _utilities.GetUserid(prefix);
            int CompanyId = int.Parse(_CompanyId);
            //-----------------------------------------
            // 1️⃣ Check Last State Was Rework Draft
            //-----------------------------------------
            // NOTE: this used to bind the COUNT(*) result to `dynamic` and call .Count() on it,
            // which -- since Dapper's dynamic row is a DapperRow/IDictionary -- returned the
            // number of COLUMNS in the row (always 1), never the actual count value. That made
            // this guard permanently a no-op, so a stray, blank/empty-content DocumentVersions
            // row (hardcoded Version "1.0", VersionType 1) was inserted on EVERY document
            // submission, not just genuine rework-after-rejection cases. Later, when the document
            // reached Post-Training Authorization, the promotion step (VersionType 1 -> 2) turned
            // BOTH the real Draft row and this stray row into simultaneously-Effective rows,
            // which is what made downstream "current version" lookups (e.g. the Word-merge
            // template placeholder) non-deterministically pick the wrong one.
            var wasReworkedCount = await _common.ExecuteScalarAsync<long>(@"
                SELECT COUNT(*)
                        FROM DocumentStateHistory
                        WHERE CompanyId = @CompanyId
                          AND DocumentId = @DocumentId
                          AND ToStateId = 1
                          AND WorkflowExecutionId IS NOT NULL
                          -- Only a send-back in the CURRENT round counts. A document reverted once
                          -- before it first became Effective kept that row forever, so every later
                          -- Revision looked 'reworked' on its first submission and was bumped
                          -- 2.0 -> 2.1 (and 2.1 -> 2.2 next time). A send-back that predates the
                          -- latest Effective transition belongs to a round that already finished.
                          AND Id > COALESCE((
                              SELECT MAX(h.Id) FROM DocumentStateHistory h
                              WHERE h.CompanyId = @CompanyId
                                AND h.DocumentId = @DocumentId
                                AND h.ToStateId = (SELECT Id FROM DocumentStates WHERE Code = 'EFFECTIVE')
                          ), 0);",
            new { companyId, documentId }, transaction);

            if (wasReworkedCount == 0)
                return;

            //-----------------------------------------
            // 2️⃣ Get the current Draft version number
            //-----------------------------------------
            var currentVersion = await _common.ExecuteScalarAsync<string>(@"
                SELECT Version
                FROM DocumentVersions
                WHERE CompanyId = @CompanyId
                  AND DocumentId = @DocumentId
                  AND VersionType = 1
                  AND IsActive = TRUE
                ORDER BY CreatedAt DESC, Id DESC
                LIMIT 1",
            new { companyId, documentId }, transaction);

            if (string.IsNullOrWhiteSpace(currentVersion))
                throw new Exception("No valid document content found to promote.");

            //-----------------------------------------
            // 3️⃣ Archive the reverted attempt, open a new Draft version (e.g. "1.0" -> "1.1")
            //-----------------------------------------
            // The attempt the approver sent back stays in the table as its own archived row, so
            // the document keeps a visible record of every version it went through rather than
            // just its latest one -- that history is what the Revision History panel lists.
            //
            // Archiving means VersionType = 3, not merely IsActive = FALSE: MakeDocumentEffectiveAsync
            // promotes EVERY VersionType = 1 row to Effective, so a superseded attempt left at
            // VersionType = 1 would be promoted alongside the real one and the document would end
            // up with two simultaneously-current versions. That was the original defect here.
            //
            // The bump is taken from the highest number claimed anywhere in this document's chain,
            // not just this document's own current version. A document that has already been
            // revised shares its numbering with its revisions: if a revision is sitting at 2.1 and
            // an earlier attempt at 2.0 is resubmitted, bumping 2.0 in isolation would mint a second
            // 2.1. Falling back to this document's own version keeps the ordinary case (a plain
            // document reverted once, "1.0" -> "1.1") exactly as it was.
            var claimedVersion = await _common.ExecuteScalarAsync<string>(@"
                WITH RECURSIVE Ancestors AS (
                    SELECT Id, ParentDocumentId, 0 AS Depth
                    FROM Documents WHERE Id = @DocumentId AND CompanyId = @CompanyId
                    UNION ALL
                    SELECT d.Id, d.ParentDocumentId, a.Depth + 1
                    FROM Documents d
                    INNER JOIN Ancestors a ON d.Id = a.ParentDocumentId
                    WHERE d.CompanyId = @CompanyId
                ),
                RootDoc AS (SELECT Id AS RootId FROM Ancestors ORDER BY Depth DESC LIMIT 1),
                Chain AS (
                    SELECT r.RootId AS Id FROM RootDoc r
                    UNION ALL
                    SELECT d.Id FROM Documents d
                    INNER JOIN Chain c ON d.ParentDocumentId = c.Id
                    WHERE d.CompanyId = @CompanyId
                ),
                Claimed AS (
                    SELECT dv.Version AS Version
                    FROM DocumentVersions dv
                    INNER JOIN Chain c ON c.Id = dv.DocumentId
                    WHERE dv.CompanyId = @CompanyId AND COALESCE(dv.IsDeleted, FALSE) = FALSE
                    UNION ALL
                    SELECT dr.RowVersion AS Version
                    FROM DocumentRequests dr
                    INNER JOIN Chain c ON c.Id = dr.ParentDocumentId
                    WHERE dr.CompanyId = @CompanyId AND COALESCE(dr.IsDeleted, FALSE) = FALSE
                )
                SELECT Version FROM Claimed
                WHERE Version ~ '^[0-9]+\.[0-9]+$'
                ORDER BY split_part(Version, '.', 1)::int DESC,
                         split_part(Version, '.', 2)::int DESC
                LIMIT 1;",
            new { companyId, documentId }, transaction);

            var newVersion = IncrementMinorVersion(
                CompareVersions(claimedVersion, currentVersion) > 0 ? claimedVersion : currentVersion);

            // ArchiveReason is what the Revision History panel shows as this row's status. A
            // VersionType 3 row is reached two different ways -- an attempt sent back for rework
            // (here) and an effective version replaced by a newer one (MakeDocumentEffectiveAsync)
            // -- and VersionType alone cannot tell them apart, so each writes its own reason.
            await _common.ExecuteAsync(@"
                UPDATE DocumentVersions
                SET VersionType = 3,
                    IsActive = FALSE,
                    ArchiveReason = 'Reverted',
                    LastModifiedAt = NOW(),
                    LastModifiedBy = @UserId
                WHERE CompanyId = @CompanyId
                  AND DocumentId = @DocumentId
                  AND VersionType = 1
                  AND IsActive = TRUE;",
            new { companyId, documentId, UserId = empCode }, transaction);

            // Content is carried forward from the archived row. By this point
            // AttachOrUpdateTemplateAsync has already written the resubmitted content onto it, so
            // both rows hold the resubmitted text -- the reverted attempt's own wording is not
            // recoverable here, and never was. What the archived row preserves is the fact of the
            // attempt and its version number.
            await _common.ExecuteAsync(@"
                INSERT INTO DocumentVersions
                (
                    CompanyId, DocumentId, Version, VersionType, Content, IsActive,
                    CreatedBy, LastModifiedBy
                )
                SELECT
                    CompanyId, DocumentId, @Version, 1, Content, TRUE,
                    @UserId, @UserId
                FROM DocumentVersions
                WHERE CompanyId = @CompanyId
                  AND DocumentId = @DocumentId
                  AND VersionType = 3
                ORDER BY Id DESC
                LIMIT 1;",
            new { companyId, documentId, Version = newVersion, UserId = empCode }, transaction);

        }
        catch (Exception)
        {
            throw;
        }
    }


    public async Task<bool> ApproveDocumentAsync(ActionOnDocument input)
    {
        await using var transaction = await _common.BeginTransactionAsync();

        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            //var prefix = _utilities.GetPrefix(clientIp);
            //var userId = _utilities.GetUserid(prefix);
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            //var userId = await GetEmployeeID(input.EmployeeCode);
            //-------------------------------------------------
            // 1️⃣ Get Current Active Step
            //-------------------------------------------------

            // Refuse before writing anything if this workflow has already finished. The active-step
            // check below is the primary guard but is not sufficient on its own: a second action
            // that still found an active step would re-run the whole post-action chain, which is how
            // one obsoletion retired its parent twice (Obsolete -> Obsolete) and wrote a duplicate
            // APPROVED transition. Re-actioning a completed workflow is never valid.
            var executionStatus = await _common.ExecuteScalarAsync<string>(@"
                SELECT Status FROM WorkflowExecutions
                WHERE Id = @ExecutionId AND CompanyId = @CompanyId;",
                new { input.ExecutionId, CompanyId }, transaction);

            if (string.Equals(executionStatus, "Completed", StringComparison.OrdinalIgnoreCase))
                throw new CustomException(
                    "This document has already been actioned and its approval workflow is complete. Please refresh the list.", 409);

            var currentStep = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT *
                FROM WorkflowExecutionSteps
                WHERE CompanyId = @CompanyId
                AND WorkflowExecutionId = @ExecutionId
                AND IsActive = TRUE;",
            new { CompanyId, input.ExecutionId }, transaction);

            if (currentStep == null)
                throw new CustomException(await DescribeMissingStepAsync(CompanyId, input.ExecutionId, transaction), 409);

            // Fetch document info for notifications
            var docInfo = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT d.Title, dv.Version, d.CreatedBy
                FROM Documents d
                LEFT JOIN DocumentVersions dv ON dv.DocumentId = d.Id
                WHERE d.Id = @DocumentId
                ORDER BY dv.CreatedAt DESC LIMIT 1;", new { DocumentId = input.DocumentId }, transaction);
            var notifyPlaceholders = new Dictionary<string, string> { { "Doc Name", Convert.ToString(docInfo?.title) ?? "Unknown" }, { "V#", Convert.ToString(docInfo?.version) ?? "1.0" } };

            var approverDetail = await _peoplePartnersComponent.GetEmployeeByEmpIdAsync(input.EmpId);
            string approverName = (approverDetail?.firstname + " " + approverDetail?.midname + " " + approverDetail?.lastname).Replace("  ", " ").Trim();

            //-------------------------------------------------
            // 2️⃣ Approve Current Step
            //-------------------------------------------------

            // Extra approvers chosen by the person approving. Added BEFORE their step is closed, so the
            // "next step" lookup below simply finds whichever one now follows them.
            if (input.AdHocApprovers != null && input.AdHocApprovers.Any())
                await AddAdHocApproversAsync(CompanyId, empCode, input.DocumentId, input.ExecutionId, currentStep, input.AdHocApprovers, transaction);

            await _common.ExecuteAsync(@"
                UPDATE WorkflowExecutionSteps
                SET Decision = 'Approved',
                    Observation = @Observation,
                    ActionAt = NOW(),
                    IsActive = FALSE
                WHERE Id = @StepId;",
            new { Observation = input.Observation, StepId = currentStep.id }, transaction);

            //-------------------------------------------------
            // 3️⃣ Find Next Step
            //-------------------------------------------------

            // A later approver who has left the company (HCMS status 0) is skipped: the document goes to the next one.
            await EmployeeStatusHelper.RemoveSeparatedWaitingStepsAsync(_common, CompanyId, Convert.ToInt64(input.ExecutionId), Convert.ToInt32(currentStep.steporder), transaction);

            List<string> nextStepApprovers = new List<string>();
            var nextStep = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT *
                FROM WorkflowExecutionSteps
                WHERE CompanyId = @CompanyId
                AND WorkflowExecutionId = @ExecutionId
                AND StepOrder > @CurrentOrder
                ORDER BY StepOrder
                LIMIT 1;",
            new
            {
                CompanyId,
                input.ExecutionId,
                CurrentOrder = currentStep.steporder
            }, transaction);

            //-------------------------------------------------
            // 4️⃣ Activate Next Step OR Complete Workflow
            //-------------------------------------------------

            if (nextStep != null)
            {
                // Activate next approver. Only activated: the observation just given belongs to the step that was
                // approved above. It used to be copied onto this step as well, so the next approver's entry in the
                // Observation History showed the previous approver's words before they had done anything.
                await _common.ExecuteAsync(@"
                    UPDATE WorkflowExecutionSteps
                    SET IsActive = TRUE
                    WHERE Id = @NextStepId;",
                new { NextStepId = nextStep.id }, transaction);

                nextStepApprovers = await _workflowStepComponent.GetNextStepApproversAsync(CompanyId, input.ExecutionId, (int)nextStep.steporder, transaction);
            }
            else
            {
                // No more steps → Complete Workflow
                await _common.ExecuteAsync(@"
                    UPDATE WorkflowExecutions
                    SET Status = 'Completed',
                        CompletedAt = NOW()
                    WHERE Id = @ExecutionId
                    AND CompanyId = @CompanyId;",
                new { input.ExecutionId, CompanyId }, transaction);

                //-------------------------------------------------
                // Move Document → Approved
                //-------------------------------------------------

                await _common.ExecuteAsync(@"
                    INSERT INTO DocumentStateHistory
                    (
                        CompanyId, DocumentId, FromStateId, ToStateId, WorkflowExecutionId, ChangedBy
                    )
                    VALUES
                    (
                        @CompanyId, @DocumentId,
                        (SELECT Id FROM DocumentStates WHERE Code = 'PENDING_APPROVAL'),
                        (SELECT Id FROM DocumentStates WHERE Code = 'APPROVED'),
                        @ExecutionId, @empCode
                    );",
                new
                {
                    CompanyId,
                    input.DocumentId,
                    input.ExecutionId,
                    empCode
                }, transaction);
            }

            if (!nextStepApprovers.Any())
            {
                await HandlePostApprovalAsync(CompanyId, input.DocumentId, empCode, transaction);
            }

            if (nextStepApprovers.Any() && docInfo != null)
            {
                foreach (var approver in nextStepApprovers)
                {
                    await _notificationComponent.TriggerNotificationAsync(NotificationScenario.DocumentApprovedForwarded, CompanyId, input.DocumentId, approver, notifyPlaceholders, transaction);
                }
            }
            else if (nextStep == null && docInfo?.createdby != null)
            {
                // Last approver has approved -- tell the initiator. An Obsoletion already sends its
                // own DocumentObsoleted notification to the initiator (CompleteObsoletionAsync).
                var executionActivity = await _common.ExecuteScalarAsync<string>(@"
                    SELECT ActivityTypeCode FROM WorkflowExecutions
                    WHERE Id = @ExecutionId AND CompanyId = @CompanyId;",
                    new { input.ExecutionId, CompanyId }, transaction);

                if (!string.Equals(executionActivity, "DRT-0003", StringComparison.OrdinalIgnoreCase))
                {
                    notifyPlaceholders["Approver"] = approverName;
                    await _notificationComponent.TriggerNotificationAsync(NotificationScenario.DocumentApproved, CompanyId, input.DocumentId, (string)docInfo.createdby, notifyPlaceholders, transaction);
                }
            }

            var approveSnapshotJson = await BuildDocumentSnapshotJson(CompanyId, input.DocumentId, transaction);
            await _auditLogComponent.LogActionAsync(CompanyId, empCode, "Document Approved", "Document",
                input.DocumentId, _clientContextService.GetRequestIpAddress(), newValues: approveSnapshotJson, transaction: transaction);

            await transaction.CommitAsync();

            return true;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    /* 7️⃣ MakeDocumentEffectiveAsync
    🚫 Usually NOT endpoint
    This depends on your compliance model.
    Two scenarios:

    Scenario A — Effective immediately after approval
    Call internally inside:
    ApproveDocumentAsync()
    /
    / 
    Scenario B — Requires Training / Authorization
    Then this becomes internal orchestration triggered after:
    Training completion
    Authorization workflow completion
    Still not a public endpoint.
    */


    /* 
     *  Draft Request
            ↓
        Modify Users / Distribution
            ↓
        Submit
            ↓
        Approve
            ↓
        Create Document
            ↓
        Promote Audience
            ↓
        Make Effective
            ↓
        AUTO CREATE TRAINING MATRIX ✅
     */
    public async Task<bool> MakeDocumentEffectiveAsync(int companyId, int documentId, string empCode, IDbTransaction transaction = null)
    {
        try
        {
            // Backstop. This is the one shared method that promotes a version and writes EFFECTIVE,
            // so it is the last place an Obsoletion could slip through and become a live document.
            // It is retired here instead -- the same outcome CompleteObsoletionAsync produces, minus
            // the notifications, which the caller that owns the obsoletion has already sent.
            var activityTypeCode = await _common.ExecuteScalarAsync<string>(
                "SELECT ActivityTypeCode FROM Documents WHERE Id = @documentId AND CompanyId = @companyId;",
                new { companyId, documentId }, transaction);

            if (string.Equals(activityTypeCode, "DRT-0003", StringComparison.OrdinalIgnoreCase))
            {
                await _common.ExecuteAsync(@"
                    INSERT INTO DocumentStateHistory (CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy)
                    VALUES (@CompanyId, @DocumentId,
                        (SELECT ToStateId FROM DocumentStateHistory WHERE DocumentId = @DocumentId ORDER BY ChangedAt DESC, Id DESC LIMIT 1),
                        (SELECT Id FROM DocumentStates WHERE Code = 'OBSOLETE'), @UserId)",
                    new { CompanyId = companyId, DocumentId = documentId, UserId = empCode }, transaction);

                return true;
            }

            //var clientIp = _clientContextService.GetClientIP();
            //var prefix = _utilities.GetPrefix(clientIp);
            //var userId = _utilities.GetUserid(prefix);

            //-----------------------------------------
            // Activate Final Version
            //-----------------------------------------

            // 1. Archive previous effective versions (Critical for UC-22 Revisions)
            await _common.ExecuteAsync(@"
                UPDATE DocumentVersions 
                SET VersionType = 3, 
                    IsActive = FALSE,
                    ArchiveReason = 'Revised'
                WHERE DocumentId = @DocumentId 
                  AND VersionType = 2 
                  AND CompanyId = @CompanyId;", new { companyId, documentId }, transaction);

            // 2. Promote the current Draft version to Effective
            await _common.ExecuteAsync(@"
                UPDATE DocumentVersions
                SET VersionType = 2
                WHERE CompanyId = @CompanyId
                  AND DocumentId = @DocumentId
                  AND VersionType = 1
            ", new { companyId, documentId }, transaction);

            // A revision's Document Users / Distribution List become the document's now that its version is in force.
            await ApplyStagedRevisionDistributionsAsync(companyId, documentId, transaction);

            //-----------------------------------------
            // Approved → Effective
            //-----------------------------------------
            await _common.ExecuteAsync(@"
                INSERT INTO DocumentStateHistory
                (
                    CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy
                )
                VALUES
                (
                    @CompanyId, @DocumentId,
                    (SELECT ToStateId FROM DocumentStateHistory WHERE DocumentId = @DocumentId ORDER BY ChangedAt DESC, Id DESC LIMIT 1),
                    (SELECT Id FROM DocumentStates WHERE Code = 'EFFECTIVE'),
                    @UserId
                )",
            new { CompanyId = companyId, DocumentId = documentId, UserId = empCode }, transaction);


            //if (isLocalTransaction)
            //{
            //    await ((System.Data.Common.DbTransaction)transaction).CommitAsync();
            //}


            var docInfo = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT d.Title, dv.Version, d.CreatedBy
                FROM Documents d
                LEFT JOIN DocumentVersions dv ON dv.DocumentId = d.Id AND dv.VersionType = 2
                WHERE d.Id = @DocumentId
                ORDER BY dv.CreatedAt DESC LIMIT 1", new { DocumentId = documentId }, transaction);

            string initiatorId = "";
            if (docInfo != null && docInfo!.createdby != null)
            {
                //int.TryParse(Convert.ToString(docInfo.createdby), out initiatorId);
                initiatorId = docInfo!.createdby;
            }

            if (initiatorId != string.Empty)
            {
                var notifyPlaceholders = new Dictionary<string, string> { { "Doc Name", Convert.ToString(docInfo.title) ?? "Unknown" }, { "V#", Convert.ToString(docInfo.version) ?? "1.0" }, { "Date", DateTime.Now.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture) } };
                await _notificationComponent.TriggerNotificationAsync(NotificationScenario.DocumentAuthorizedEffective, companyId, documentId, initiatorId, notifyPlaceholders, transaction);
            }

            return true;
        }
        catch
        {
            //if (isLocalTransaction)
            {
                await ((System.Data.Common.DbTransaction)transaction).RollbackAsync();
            }
            throw;
        }
        //finally
        //{
        //    //if (isLocalTransaction && transaction != null)
        //    {
        //        transaction.Dispose();
        //    }
        //}
    }

    public async Task NotifyPendingUsersAsync(int companyId, int documentId, IDbTransaction tx = null)
    {

        var users = await _common.QueryAsync<dynamic>(@"
            SELECT 
                dut.EmployeeCode,
                u.Email,
                d.Title
            FROM DocumentUserTraining dut
            JOIN tblEmployee u ON u.empcode = dut.EmployeeCode AND u.CompanyId = @CompanyId
            JOIN Documents d ON d.Id = dut.DocumentId
            WHERE dut.CompanyId = @CompanyId
              AND dut.DocumentId = @DocumentId              
              AND dut.TrainingStatus = 0
              AND dut.IsActive = TRUE
              AND dut.IsDeleted = FALSE;
            ", new { companyId, documentId }, tx);

        foreach (var user in users)
        {
            var placeholders = new Dictionary<string, string>
            {
                { "Doc Name", (string)user.title },
                { "V#", "Latest" }
            };

            // Utilize the central notification engine to broadcast SignalR, save to DB, and send Email
            await _notificationComponent.TriggerNotificationAsync(
                NotificationScenario.TrainingProofRequired,
                companyId,
                documentId,
                Convert.ToString(user.employeecode),
                placeholders, tx);
        }
    }

    //This method will be used later
    public async Task<bool> CompleteDocumentTrainingAsync(CompleteDocumentTrainingDto dto)
    {
        await using var tx = await _common.BeginTransactionAsync();

        try
        {
            string CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            var prefix = _utilities.GetPrefix(clientIp);
            //var userId = _utilities.GetUserid(prefix);


            //-----------------------------------------
            // 1️⃣ Update Training Status
            //-----------------------------------------
            var rows = await _common.ExecuteAsync(@"
                UPDATE DocumentUserTraining
                SET
                    TrainingStatus = 1, -- Completed
                    TrainingProofUrl = @ProofUrl,
                    AssessmentScore = @Score,
                    LastModifiedAt = NOW(),
                    LastModifiedBy = @UserId
                WHERE CompanyId = @CompanyId
                  AND DocumentId = @DocumentId
                  AND EmployeeCode = @UserId
                  AND IsActive = TRUE
                  AND IsDeleted = FALSE;
                ",
            new
            {
                CompanyId,
                dto.DocumentId,
                dto.UserId,
                ProofUrl = dto.TrainingProofUrl,
                Score = dto.AssessmentScore
            }, tx);

            if (rows == 0)
                throw new Exception("Training record not found.");

            //-----------------------------------------
            // 2️⃣ Mark Notification as Read
            //-----------------------------------------
            await _common.ExecuteAsync(@"
            UPDATE Notifications
            SET IsRead = TRUE
            WHERE CompanyId = @CompanyId
              AND UserId = @UserId
              AND RelatedEntityType = 'Document'
              AND RelatedEntityId = @DocumentId
              AND NotificationType = 2;
            ",
                new
                {
                    CompanyId,
                    dto.UserId,
                    dto.DocumentId
                }, tx);

            await tx.CommitAsync();
            return true;
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    // Public: also used by WorkflowReconcileComponent when a policy edit leaves nobody to approve a running workflow.
    public async Task HandlePostApprovalAsync(int companyId, int documentId, string userId, IDbTransaction tx)
    {

        try
        {

            // 1. Fetch document type and training policy rules
            var docInfo = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT doc.DocumentTypeCode, doc.CreatedBy, doc.ParentDocumentId, doc.ActivityTypeCode,
                       tp.TrainingRequired, tp.MinimumScore
                FROM Documents doc
                LEFT JOIN TrainingPolicies tp 
                    ON tp.DocumentTypeCode = doc.DocumentTypeCode 
                   AND tp.CompanyId = doc.CompanyId 
                   AND tp.IsActive = TRUE
                WHERE doc.Id = @DocumentId;", new { DocumentId = documentId }, tx);

            // An Obsoletion finishes HERE. It has no content to train anyone on and no version to
            // authorize -- FSD 4.1.3 disables the Users section for exactly that reason, and
            // neither Process Map has a training or authorization step after "QA Approved".
            // Falling through to the training branch below is what left the obsoletion of an SOP
            // parked in TRAINING_PENDING asking for training proof on a document being withdrawn.
            // Two shapes to recognise. New model: the execution ran against the document being
            // retired, so the activity lives on the execution. Legacy model: an obsoletion record
            // document was created (pre-fix), and carries the activity itself.
            var executionActivity = await _common.ExecuteScalarAsync<string>(@"
                SELECT ActivityTypeCode FROM WorkflowExecutions
                WHERE CompanyId = @CompanyId AND EntityType = 'Document' AND EntityId = @DocumentId
                ORDER BY Id DESC LIMIT 1;",
                new { CompanyId = companyId, DocumentId = documentId }, tx);

            if (string.Equals(executionActivity, "DRT-0003", StringComparison.OrdinalIgnoreCase)
                || string.Equals((string?)docInfo?.activitytypecode, "DRT-0003", StringComparison.OrdinalIgnoreCase))
            {
                await CompleteObsoletionAsync(
                    companyId,
                    documentId,
                    (int?)docInfo?.parentdocumentid,
                    (string?)docInfo?.createdby,
                    userId,
                    tx);
                return;
            }

            // A backstop, not the rule. Numbers are now issued when the document is created --
            // at Request approval for a request-driven document, at draft initiation for a direct
            // one -- so by this point there is normally one already and this does nothing. It stays
            // for documents drafted before that change, which reached approval with no number.
            await AssignDocumentNumberOnApprovalAsync(companyId, documentId, tx);

            bool requiresTraining = docInfo != null && docInfo!.trainingrequired == true;

            // When training isn't required, the document simply stays at 'APPROVED' -- it does
            // NOT skip straight to EFFECTIVE. Authorization is a separate, always-expected gate:
            // AuthorizeDocumentPostTrainingAsync already explicitly allows authorizing directly
            // from 'APPROVED' when there's no training (`!trainingRequired && currentStateCode
            // == "APPROVED"`), and GetPendingAuthorizationsAsync already lists 'APPROVED' as
            // authorization-eligible too -- both were already correctly built for this case. The
            // previous `await MakeDocumentEffectiveAsync(...)` call here shortcut past that
            // entirely for any document type with no training policy (e.g. Policies, or any type
            // with no TrainingPolicies row at all), silently skipping Authorization -- exactly
            // the reported bug: only SOP (which has training) ever reached the Authorization
            // screen; everything else went straight to Effective unauthorized.
            if (requiresTraining)
            {

                // 2. If Training is required, Transition to TRAINING_PENDING
                var stateId = await _common.QueryFirstOrDefaultAsync<int?>(@"SELECT Id FROM DocumentStates WHERE Code = 'TRAINING_PENDING'", tx);
                if (stateId == null)
                    throw new Exception("DocumentStates is missing the 'TRAINING_PENDING' code.");

                await _common.ExecuteAsync(@"
                    INSERT INTO DocumentStateHistory (CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy, ChangedAt)
                    VALUES (@CompanyId, @DocumentId,
                        (SELECT ToStateId FROM DocumentStateHistory WHERE DocumentId = @DocumentId ORDER BY ChangedAt DESC, Id DESC LIMIT 1),
                        @ToStateId, @UserId, NOW());",
                    new { CompanyId = companyId, DocumentId = documentId, ToStateId = stateId, UserId = userId }, tx);

                // 3. Create the Parent Training Record. ReadyForAuthorization starts FALSE — it only
                // flips to TRUE once AcknowledgeAndSendForAuthorizationAsync actually runs.
                await _common.ExecuteAsync(@"
                    INSERT INTO DocumentTraining
                    (CompanyId, DocumentId, TrainingMode,TrainingStatus,TrainingProofURL, AssessmentScore, ValidationStatus, ReadyForAuthorization, IsActive, IsDeleted, CreatedAt, CreatedBy, LastModifiedAt, LastModifiedBy)
                    VALUES
                    (@CompanyId, @DocumentId, 1, 0,'', 0, 0, FALSE, TRUE, FALSE, NOW(), @UserId, NOW(), @UserId);",
                    new { CompanyId = companyId, DocumentId = documentId, UserId = (string)docInfo.createdby }, tx);


                // 4. Notify Users about assigned training (Those already saved during Document Submit)
                await NotifyPendingUsersAsync(companyId, documentId, tx);
            }

        }
        catch (Exception ex)
        {
            throw ex;
        }
    }

    /// <summary>
    /// Turns "no active step" into something a user can act on. The step being gone almost always
    /// means the document was already actioned -- usually from a grid row that had gone stale --
    /// rather than anything being genuinely broken.
    /// </summary>
    private async Task<string> DescribeMissingStepAsync(int companyId, int executionId, IDbTransaction tx)
    {
        var status = await _common.ExecuteScalarAsync<string>(@"
            SELECT Status FROM WorkflowExecutions WHERE Id = @ExecutionId AND CompanyId = @CompanyId;",
            new { ExecutionId = executionId, CompanyId = companyId }, tx);

        return status switch
        {
            null => "This approval workflow no longer exists. Please refresh the list.",
            "Completed" => "This document has already been actioned and its approval workflow is complete. Please refresh the list.",
            "Rejected" => "This document has already been rejected. Please refresh the list.",
            "Reworked" => "This document has already been sent back for rework. Please refresh the list.",
            _ => "There is no approval step currently awaiting action on this document. Please refresh the list."
        };
    }

    /// <summary>
    /// Finishes an Obsoletion at final approval -- the point both specifications name:
    ///   BL-012: "Upon final approval of the Obsoletion Request, the document status is changed to
    ///           Inactive, and the Effective To date is set to the date of obsoletion."
    ///   Document Obsoletion Process Map: "Once RDO is marked 'QA Approved' for Obsoletion, System
    ///           'inactive' the Document and Generates Document Obsoletion Details."
    /// </summary>

    /// <summary>
    /// Issues the document number for a document that has just completed its approval (BL-001).
    ///
    /// Only the direct-create path leaves it unset: a Request-driven document is numbered when
    /// its Request is approved, which is the moment BL-001 actually names, and a Revision keeps
    /// the number the document already has. So this is a no-op for everything else, which is why
    /// it is written as "fill it in if it is missing" rather than "generate one".
    /// </summary>
    /// <summary>
    /// The number a document would be issued if it were approved now, for a document that has
    /// not been issued one yet. Returns the real number once there is one.
    ///
    /// BL-001 issues the number on final approval, so before that there is nothing stored -- but
    /// the approver's screen calls its column "Proposed Document Number" and is meant to show the
    /// suggestion. This produces it from the same generator that will issue the real one, so the
    /// two cannot disagree.
    ///
    /// It is a proposal, not a reservation: nothing is written and no sequence is consumed, so if
    /// another document in the same cabinet and type is approved first, this one moves on by one.
    /// </summary>
    public async Task<string?> ResolveProposedDocumentNumberAsync(int companyId, int documentId, IDbTransaction? tx = null)
    {
        var doc = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT DocumentNumber, DocumentTypeCode, DivisionCode, DepartmentCode,
                   SubDepartmentCode, BusinessDomainCode
            FROM Documents WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
            new { DocumentId = documentId, CompanyId = companyId }, tx);

        if (doc == null)
            return null;

        var issued = (string?)doc.documentnumber;
        if (!string.IsNullOrWhiteSpace(issued))
            return issued;

        return await GenerateDocumentNumberAsync(
            companyId,
            (string?)doc.divisioncode,
            (string?)doc.departmentcode,
            (string?)doc.subdepartmentcode,
            (string?)doc.documenttypecode,
            parentDocumentId: null,
            (string?)doc.businessdomaincode,
            tx);
    }

    /// <summary>
    /// Proposed numbers for whichever of <paramref name="documentIds"/> have not been issued one
    /// yet. Documents that already have a number are absent from the result -- their real number
    /// stands.
    ///
    /// One generator call per distinct cabinet-and-type, not per document: the prefix and the
    /// sequence both come from that grouping, so a page showing twenty documents from one cabinet
    /// costs one lookup rather than twenty.
    /// </summary>
    /// <summary>
    /// The number each of these cabinet-and-type scopes would be issued next, one generator call
    /// per distinct scope. For callers that know the placement but have no Document row yet -- a
    /// Request still awaiting approval.
    /// </summary>
    public async Task<Dictionary<int, string>> ProposeNumbersForScopesAsync(
        int companyId,
        IEnumerable<(int Key, string Division, string Department, string SubDepartment, string BusinessDomain, string DocumentType)> scopes,
        IDbTransaction tx = null)
    {
        var proposals = new Dictionary<int, string>();

        foreach (var group in scopes.GroupBy(x => new { x.Division, x.Department, x.SubDepartment, x.BusinessDomain, x.DocumentType }))
        {
            var first = await GenerateDocumentNumberAsync(
                companyId, group.Key.Division, group.Key.Department, group.Key.SubDepartment,
                group.Key.DocumentType, parentDocumentId: null, group.Key.BusinessDomain, tx);

            if (string.IsNullOrWhiteSpace(first))
                continue;

            // Consecutive from there, oldest first, so one list never shows the same number twice.
            int offset = 0;
            foreach (var scope in group.OrderBy(x => x.Key))
            {
                proposals[scope.Key] = offset == 0 ? first : AddToDocumentNumber(first, offset);
                offset++;
            }
        }

        return proposals;
    }

    private async Task<Dictionary<int, string>> ProposeDocumentNumbersAsync(
        int companyId, IEnumerable<int> documentIds, IDbTransaction? tx = null)
    {
        var proposals = new Dictionary<int, string>();
        var ids = documentIds.Distinct().ToArray();
        if (ids.Length == 0)
            return proposals;

        var pending = (await _common.QueryAsync<dynamic>(@"
            SELECT Id, DocumentTypeCode, DivisionCode, DepartmentCode, SubDepartmentCode, BusinessDomainCode
            FROM Documents
            WHERE CompanyId = @CompanyId
              AND Id = ANY(@Ids)
              AND DocumentNumber IS NULL
              AND IsDeleted = FALSE
            ORDER BY Id;",
            new { CompanyId = companyId, Ids = ids }, tx)).ToList();

        foreach (var group in pending.GroupBy(r => new
        {
            Division = (string?)r.divisioncode,
            Department = (string?)r.departmentcode,
            SubDepartment = (string?)r.subdepartmentcode,
            BusinessDomain = (string?)r.businessdomaincode,
            DocumentType = (string?)r.documenttypecode,
        }))
        {
            var first = await GenerateDocumentNumberAsync(
                companyId, group.Key.Division, group.Key.Department, group.Key.SubDepartment,
                group.Key.DocumentType, parentDocumentId: null, group.Key.BusinessDomain, tx);

            if (string.IsNullOrWhiteSpace(first))
                continue;

            // Consecutive from there, oldest first -- see the note on this method.
            int offset = 0;
            foreach (var row in group.OrderBy(r => (int)r.id))
            {
                proposals[(int)row.id] = offset == 0 ? first : AddToDocumentNumber(first, offset);
                offset++;
            }
        }

        return proposals;
    }

    /// <summary>
    /// Adds <paramref name="offset"/> to the trailing sequence of a document number, keeping its
    /// width (e.g. "IT-II-SOP-003" + 2 -> "IT-II-SOP-005"). A number that does not end in digits
    /// is returned unchanged rather than mangled.
    /// </summary>
    private static string AddToDocumentNumber(string number, int offset)
    {
        int cut = number.LastIndexOf('-');
        if (cut < 0 || cut == number.Length - 1)
            return number;

        var tail = number[(cut + 1)..];
        if (!int.TryParse(tail, out int sequence))
            return number;

        return number[..(cut + 1)] + (sequence + offset).ToString().PadLeft(tail.Length, '0');
    }

    private async Task AssignDocumentNumberOnApprovalAsync(int companyId, int documentId, IDbTransaction tx)
    {
        var doc = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT DocumentNumber, DocumentTypeCode, DivisionCode, DepartmentCode,
                   SubDepartmentCode, BusinessDomainCode, ParentDocumentId
            FROM Documents WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
            new { DocumentId = documentId, CompanyId = companyId }, tx);

        if (doc == null || !string.IsNullOrWhiteSpace((string?)doc.documentnumber))
            return;

        var number = await GenerateDocumentNumberAsync(
            companyId,
            (string?)doc.divisioncode,
            (string?)doc.departmentcode,
            (string?)doc.subdepartmentcode,
            (string?)doc.documenttypecode,
            parentDocumentId: null,
            (string?)doc.businessdomaincode,
            tx);

        await _common.ExecuteAsync(@"
            UPDATE Documents SET DocumentNumber = @DocumentNumber, LastModifiedAt = NOW()
            WHERE Id = @DocumentId AND CompanyId = @CompanyId AND DocumentNumber IS NULL;",
            new { DocumentNumber = number, DocumentId = documentId, CompanyId = companyId }, tx);
    }
    private async Task CompleteObsoletionAsync(
        int companyId, int documentId, int? parentDocumentId, string? initiator, string userId, IDbTransaction tx)
    {
        // The document actually being retired is the parent; this document is only the record that
        // carried the obsoletion through its approval workflow.
        int retiredDocumentId = parentDocumentId ?? documentId;

        // Idempotent: if the document is already retired there is nothing to do, and repeating the
        // transition would write a meaningless Obsolete -> Obsolete row into its history.
        bool alreadyRetired = await _common.ExecuteScalarAsync<bool>(@"
            SELECT COALESCE((
                SELECT ds.Code = 'OBSOLETE'
                FROM DocumentStateHistory dsh
                JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                WHERE dsh.DocumentId = @DocumentId AND dsh.CompanyId = @CompanyId
                ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
            ), FALSE);",
            new { DocumentId = retiredDocumentId, CompanyId = companyId }, tx);

        if (alreadyRetired)
            return;

        // 1. Retire the document (BL-012). Written as a transition from whatever state it is in now,
        //    so the history reads Effective -> Obsolete instead of losing the previous state.
        await _common.ExecuteAsync(@"
            INSERT INTO DocumentStateHistory (CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy, ChangedAt)
            VALUES (@CompanyId, @DocumentId,
                (SELECT ToStateId FROM DocumentStateHistory WHERE DocumentId = @DocumentId ORDER BY ChangedAt DESC, Id DESC LIMIT 1),
                (SELECT Id FROM DocumentStates WHERE Code = 'OBSOLETE'), @UserId, NOW());",
            new { CompanyId = companyId, DocumentId = retiredDocumentId, UserId = userId }, tx);

        // 1b. Retire the issued version and mark the document inactive.
        //
        //     BL-012 retires the document, not merely its status line. Without these two the
        //     document kept IsActive = TRUE and kept a VersionType = 2 (effective) row, so
        //     anything reading those rather than the state history still treated it as a live
        //     issued document -- it was still being offered for revision, and FSD 6.1/6.2 ask
        //     for Inactive documents to be excluded from reports.
        await _common.ExecuteAsync(@"
            UPDATE DocumentVersions
               SET VersionType = 3,
                   IsActive = FALSE,
                   ArchiveReason = 'Obsoleted',
                   LastModifiedAt = NOW(),
                   LastModifiedBy = @UserId
             WHERE CompanyId = @CompanyId AND DocumentId = @DocumentId AND VersionType = 2;

            UPDATE Documents
               SET IsActive = FALSE, LastModifiedAt = NOW(), LastModifiedBy = @UserId
             WHERE CompanyId = @CompanyId AND Id = @DocumentId;",
            new { CompanyId = companyId, DocumentId = retiredDocumentId, UserId = userId }, tx);

        // 2. The obsoletion record itself is finished. OBSOLETE is terminal, so it stops being
        //    listed as live work -- without this it stayed at APPROVED indefinitely.
        if (parentDocumentId.HasValue)
        {
            await _common.ExecuteAsync(@"
                INSERT INTO DocumentStateHistory (CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy, ChangedAt)
                VALUES (@CompanyId, @DocumentId,
                    (SELECT ToStateId FROM DocumentStateHistory WHERE DocumentId = @DocumentId ORDER BY ChangedAt DESC, Id DESC LIMIT 1),
                    (SELECT Id FROM DocumentStates WHERE Code = 'OBSOLETE'), @UserId, NOW());",
                new { CompanyId = companyId, DocumentId = documentId, UserId = userId }, tx);
        }

        var retired = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT d.Title,
                   (SELECT dv.Version FROM DocumentVersions dv
                     WHERE dv.DocumentId = d.Id AND COALESCE(dv.IsDeleted, FALSE) = FALSE
                     ORDER BY dv.Id DESC LIMIT 1) AS Version
            FROM Documents d WHERE d.Id = @DocumentId AND d.CompanyId = @CompanyId;",
            new { DocumentId = retiredDocumentId, CompanyId = companyId }, tx);

        var placeholders = new Dictionary<string, string>
        {
            { "Doc Name", (string?)retired?.title ?? "Document" },
            { "V#", (string?)retired?.version ?? "Latest" },
            { "Date", DateTime.Now.ToString("dd-MMM-yyyy") }
        };

        // 3. Notification 14 (Document Obsoleted). The FSD lists Initiator and Division Head; the
        //    Process Map also intimates "Relevant Users & Informed Parties", which is the retired
        //    document's own distribution list.
        //
        //    Division Head is NOT resolved here: the role master (tblsetupsdetail, smsid 189) has no
        //    "Division Head" entry in this dataset, so there is nothing to look it up by. Raised with
        //    the client rather than guessed at.
        var recipients = (await _common.QueryAsync<string>(@"
            SELECT DISTINCT TRIM(dud.EmployeeCode)
            FROM DocumentUserDistributions dud
            WHERE dud.CompanyId = @CompanyId AND dud.DocumentId = @DocumentId
              AND COALESCE(TRIM(dud.EmployeeCode), '') <> ''",
            new { CompanyId = companyId, DocumentId = retiredDocumentId }, tx)).ToList();

        if (!string.IsNullOrWhiteSpace(initiator))
            recipients.Add(initiator.Trim());

        // Everyone who took part in approving this obsoletion (all the people in its workflow, not only the last approver) is told too.
        foreach (var participant in await GetWorkflowParticipantsAsync(companyId, retiredDocumentId, tx))
            recipients.Add(participant);

        // One mail per person, even if they are on the distribution list AND in the workflow (or under different zero-padding).
        var distinctRecipients = new List<string>();
        foreach (var rcp in recipients) AddRecipient(distinctRecipients, rcp);

        foreach (var recipient in distinctRecipients)
        {
            await _notificationComponent.TriggerNotificationAsync(
                NotificationScenario.DocumentObsoleted, companyId, retiredDocumentId, recipient, placeholders, tx);
        }

        // 4. BL-013 -- the DCA task, and ONLY when the distribution log actually says physical copies
        //    went out. DistributionType 1 = Physical, 2 = Digital (see DistributionTypes).
        //    The pre-existing DCA notification ignored that condition entirely, and because it
        //    filtered on smsid = 189 -- which is the whole designation master, not a DMS role list --
        //    it effectively notified the document's user distribution rather than the Document
        //    Control Associate.
        bool hasPhysicalCopies = await _common.ExecuteScalarAsync<bool>(@"
            SELECT EXISTS (
                SELECT 1 FROM DocumentRoleDistributions
                WHERE CompanyId = @CompanyId AND DocumentId = @DocumentId AND DistributionType = 1
            );",
            new { CompanyId = companyId, DocumentId = retiredDocumentId }, tx);

        if (hasPhysicalCopies)
        {
            var dcaUsers = await _common.QueryAsync<string>(@"
                SELECT DISTINCT TRIM(e.EmpCode)
                FROM tblsetupsdetail sd
                JOIN public.tblempjobprofile ejp ON ejp.roleid = sd.sdlid AND COALESCE(ejp.Active, TRUE) = TRUE
                JOIN public.tblEmployee e ON e.empid = ejp.empid
                WHERE sd.smsid = 189
                  AND sd.name ILIKE 'Document Control Associate%'
                  AND e.CompanyId = @CompanyId
                  AND COALESCE(e.Active, 1) IN (1, 2);",
                new { CompanyId = companyId }, tx);

            foreach (var dcaUser in dcaUsers.Where(u => !string.IsNullOrWhiteSpace(u)))
            {
                await _notificationComponent.TriggerNotificationAsync(
                    NotificationScenario.PhysicalCopyRetrievalTask, companyId, retiredDocumentId, dcaUser, placeholders, tx);
            }
        }

        await _auditLogComponent.LogActionAsync(companyId, userId, "Document Obsoleted", "Document",
            retiredDocumentId, _clientContextService.GetRequestIpAddress(), transaction: tx);
    }

    public async Task<bool> RejectDocumentAsync(ActionOnDocument input)
    {
        await using var transaction = await _common.BeginTransactionAsync();

        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            var empDetail = await _peoplePartnersComponent.GetEmployeeByEmpIdAsync(input.EmpId);

            //-------------------------------------------------
            // 1️⃣ Get Current Active Step
            //-------------------------------------------------

            // Refuse before writing anything if this workflow has already finished. The active-step
            // check below is the primary guard but is not sufficient on its own: a second action
            // that still found an active step would re-run the whole post-action chain, which is how
            // one obsoletion retired its parent twice (Obsolete -> Obsolete) and wrote a duplicate
            // APPROVED transition. Re-actioning a completed workflow is never valid.
            var executionStatus = await _common.ExecuteScalarAsync<string>(@"
                SELECT Status FROM WorkflowExecutions
                WHERE Id = @ExecutionId AND CompanyId = @CompanyId;",
                new { input.ExecutionId, CompanyId }, transaction);

            if (string.Equals(executionStatus, "Completed", StringComparison.OrdinalIgnoreCase))
                throw new CustomException(
                    "This document has already been actioned and its approval workflow is complete. Please refresh the list.", 409);

            var currentStep = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT *
                FROM WorkflowExecutionSteps
                WHERE CompanyId = @CompanyId
                AND WorkflowExecutionId = @ExecutionId
                AND IsActive = TRUE;",
            new { CompanyId, input.ExecutionId }, transaction);

            if (currentStep == null)
                throw new CustomException(await DescribeMissingStepAsync(CompanyId, input.ExecutionId, transaction), 409);

            // Fetch document info for notifications
            string approverName = empDetail?.firstname + " " + empDetail?.midname + " " + empDetail?.lastname;
            var docInfo = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT d.Title, dv.Version, d.CreatedBy
                FROM Documents d
                LEFT JOIN DocumentVersions dv ON dv.DocumentId = d.Id
                WHERE d.Id = @DocumentId
                ORDER BY dv.CreatedAt DESC LIMIT 1", new { DocumentId = input.DocumentId }, transaction);

            //-------------------------------------------------
            // 2️⃣ Mark Step Rejected
            //-------------------------------------------------

            await _common.ExecuteAsync(@"
                UPDATE WorkflowExecutionSteps
                SET Decision = 'Rejected',
                    Observation = @Comments,
                    ActionAt = NOW(),
                    IsActive = FALSE
                WHERE Id = @StepId;",
            new
            {
                StepId = currentStep.id,
                Comments = input.Observation
            }, transaction);

            //-------------------------------------------------
            // 3️⃣ Complete WorkflowExecution
            //-------------------------------------------------

            await _common.ExecuteAsync(@"
                UPDATE WorkflowExecutions
                SET Status = 'Rejected',
                    CompletedAt = NOW()
                WHERE Id = @ExecutionId
                AND CompanyId = @CompanyId;",
            new { input.ExecutionId, CompanyId }, transaction);

            //-------------------------------------------------
            // 4️⃣ Move Document → Closed
            //-------------------------------------------------

            await _common.ExecuteAsync(@"
                INSERT INTO DocumentStateHistory
                (
                    CompanyId, DocumentId, FromStateId, ToStateId, WorkflowExecutionId, Comments, ChangedBy
                )
                VALUES
                (
                    @CompanyId, @DocumentId, 2, (SELECT Id FROM DocumentStates WHERE Code = 'REJECTED'), @ExecutionId, @Comments, @empCode
                );",
            new
            {
                CompanyId,
                input.DocumentId,
                input.ExecutionId,
                Comments = input.Observation,
                empCode
            }, transaction);

            // A rejected revision never takes effect, so the list it proposed goes with it; the document keeps the
            // list of the version in force.
            await DiscardStagedRevisionDistributionsAsync(CompanyId, input.DocumentId, transaction);

            var rejectSnapshotJson = await BuildDocumentSnapshotJson(CompanyId, input.DocumentId, transaction);
            await _auditLogComponent.LogActionAsync(CompanyId, empCode, "Document Rejected", "Document",
                input.DocumentId, _clientContextService.GetRequestIpAddress(), newValues: rejectSnapshotJson, transaction: transaction);

            await transaction.CommitAsync();

            string initiatorId = "";
            if (docInfo != null && docInfo!.createdby != null)
            {
                //int.TryParse(Convert.ToString(docInfo!.createdby), out initiatorId);
                initiatorId = docInfo!.createdby;
            }

            // The initiator(s) and every approver who had already approved it are told (email + in-app).
            {
                var (initiators, previousApprovers) = await GetRejectRevertRecipientsAsync(
                    CompanyId, input.ExecutionId, "Document", input.DocumentId, empCode, new[] { initiatorId }, null);
                var rejectedNotifications = BuildRejectRevertNotifications(
                    NotificationScenario.DocumentRejected, input.DocumentId, initiators, previousApprovers,
                    Convert.ToString(docInfo?.title) ?? "Unknown", Convert.ToString(docInfo?.version) ?? "1.0",
                    approverName ?? empCode, input.Observation ?? "");
                if (rejectedNotifications.Count > 0)
                    _ = DispatchAuthorizationNotificationsInBackground(rejectedNotifications, CompanyId);
            }

            return true;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }


    public async Task<bool> SendBackForReworkAsync(ActionOnDocument input)
    {
        await using var transaction = await _common.BeginTransactionAsync();

        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            //var prefix = _utilities.GetPrefix(clientIp);
            //var userId = _utilities.GetUserid(prefix);
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());
            var empDetail = await _peoplePartnersComponent.GetEmployeeByEmpIdAsync(input.EmpId);

            //-------------------------------------------------
            // 1️⃣ Get Current Active Step
            //-------------------------------------------------

            // Refuse before writing anything if this workflow has already finished. The active-step
            // check below is the primary guard but is not sufficient on its own: a second action
            // that still found an active step would re-run the whole post-action chain, which is how
            // one obsoletion retired its parent twice (Obsolete -> Obsolete) and wrote a duplicate
            // APPROVED transition. Re-actioning a completed workflow is never valid.
            var executionStatus = await _common.ExecuteScalarAsync<string>(@"
                SELECT Status FROM WorkflowExecutions
                WHERE Id = @ExecutionId AND CompanyId = @CompanyId;",
                new { input.ExecutionId, CompanyId }, transaction);

            if (string.Equals(executionStatus, "Completed", StringComparison.OrdinalIgnoreCase))
                throw new CustomException(
                    "This document has already been actioned and its approval workflow is complete. Please refresh the list.", 409);

            var currentStep = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT *
                FROM WorkflowExecutionSteps
                WHERE CompanyId = @CompanyId
                AND WorkflowExecutionId = @ExecutionId
                AND IsActive = TRUE;",
            new { CompanyId, input.ExecutionId }, transaction);

            if (currentStep == null)
                throw new CustomException(await DescribeMissingStepAsync(CompanyId, input.ExecutionId, transaction), 409);

            // Fetch document info for notifications
            string approverName = empDetail?.firstname + " " + empDetail?.midname + " " + empDetail?.lastname;

            var docInfo = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT d.Title, dv.Version, d.CreatedBy
                FROM Documents d
                LEFT JOIN DocumentVersions dv ON dv.DocumentId = d.Id
                WHERE d.Id = @DocumentId
                ORDER BY dv.CreatedAt DESC LIMIT 1", new { DocumentId = input.DocumentId }, transaction);

            //-------------------------------------------------
            // 2️⃣ Mark Step Rework
            //-------------------------------------------------

            await _common.ExecuteAsync(@"
                UPDATE WorkflowExecutionSteps
                SET Decision = 'Reworked',
                    Observation = @Comments,
                    ActionAt = NOW(),
                    IsActive = FALSE
                WHERE Id = @StepId;",
            new
            {
                StepId = currentStep.id,
                Comments = input.Observation
            }, transaction);

            //-------------------------------------------------
            // 3️⃣ Complete WorkflowExecution
            //-------------------------------------------------

            await _common.ExecuteAsync(@"
                UPDATE WorkflowExecutions
                SET Status = 'Reworked',
                    CompletedAt = NOW()
                WHERE Id = @ExecutionId
                AND CompanyId = @CompanyId;",
            new { input.ExecutionId, CompanyId }, transaction);

            //-------------------------------------------------
            // 4️⃣ Move Document → Draft
            //-------------------------------------------------

            await _common.ExecuteAsync(@"
                INSERT INTO DocumentStateHistory
                (
                    CompanyId,
                    DocumentId,
                    FromStateId,
                    ToStateId,
                    WorkflowExecutionId,
                    Comments,
                    ChangedBy
                )
                VALUES
                (
                    @CompanyId,
                    @DocumentId,
                    2,
                    (SELECT Id FROM DocumentStates WHERE Code = 'DRAFT'),
                    @ExecutionId,
                    @Comments,
                    @empCode
                );",
            new
            {
                CompanyId,
                input.DocumentId,
                input.ExecutionId,
                Comments = input.Observation,
                empCode
            }, transaction);

            var reworkSnapshotJson = await BuildDocumentSnapshotJson(CompanyId, input.DocumentId, transaction);
            await _auditLogComponent.LogActionAsync(CompanyId, empCode, "Document Reverted for Rework", "Document",
                input.DocumentId, _clientContextService.GetRequestIpAddress(), newValues: reworkSnapshotJson, transaction: transaction);

            await transaction.CommitAsync();

            string initiatorId = "";
            if (docInfo != null && docInfo!.createdby != null)
            {
                //int.TryParse(Convert.ToString(docInfo.createdby), out initiatorId);
                initiatorId = docInfo!.createdby;
            }

            // The initiator(s) and every approver who had already approved it are told (email + in-app).
            {
                var (initiators, previousApprovers) = await GetRejectRevertRecipientsAsync(
                    CompanyId, input.ExecutionId, "Document", input.DocumentId, empCode, new[] { initiatorId }, null);
                var revertedNotifications = BuildRejectRevertNotifications(
                    NotificationScenario.DocumentRevertedForRework, input.DocumentId, initiators, previousApprovers,
                    Convert.ToString(docInfo?.title) ?? "Unknown", Convert.ToString(docInfo?.version) ?? "1.0",
                    approverName ?? empCode, input.Observation ?? "");
                if (revertedNotifications.Count > 0)
                    _ = DispatchAuthorizationNotificationsInBackground(revertedNotifications, CompanyId);
            }

            return true;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }


    public async Task<IEnumerable<dynamic>> GetRequestsPendingFinalizationAsync(GetApprovedRequestForDocumentCreationDto input)
    {
        try
        {

            // Basic validation (you can throw exceptions or handle differently)
            string CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());

            if (string.IsNullOrWhiteSpace(input.DocumentTypeCode))
                throw new ArgumentException("DocumentTypeCode is required", nameof(input.DocumentTypeCode));


            // ────────────────────────────────────────────────
            // Convert empty strings → null (this is the key fix)
            // ────────────────────────────────────────────────
            string? Normalize(string? value) =>
                string.IsNullOrWhiteSpace(value) ? null : value.Trim();

            var parameters = new
            {
                CompanyId = int.Parse(CompanyId),
                DocumentTypeCode = input.DocumentTypeCode.Trim(),
                DivisionCode = Normalize(input.DivisionCode),
                DepartmentCode = Normalize(input.DepartmentCode),
                SubDepartmentCode = Normalize(input.SubDepartmentCode),
                BusinessDomainCode = Normalize(input.BusinessDomainCode),
                // UserId = input.UserId   // add only if you're actually using it in WHERE
            };

            const string sql = $@"
                SELECT 
                    dr.Id,
                    dr.RequestNumber,
                    d.Id          AS DocumentId,
                    d.Title       AS DocumentTitle,
                    d.DocumentNumber

                FROM DocumentRequests dr
                INNER JOIN Documents d 
                    ON  d.CompanyId = dr.CompanyId 
                    AND d.Id        = dr.DocumentId

                WHERE dr.CompanyId       = @CompanyId
                  AND dr.Status          = 3                    -- Approved
                  AND dr.DocumentTypeCode = @DocumentTypeCode
                  AND dr.DocumentId      IS NOT NULL

                  -- This list feeds 'Creation of new document' only. Revision and Obsoletion
                  -- requests also carry a DocumentId (the document they act on) and an Approved
                  -- status, so without this they appeared here as if they were new documents to
                  -- create; they are picked from their own grids on this screen instead.
                  AND COALESCE(dr.DocumentRequestTypeCode, 'DRT-0001') = 'DRT-0001'
                  AND dr.ParentDocumentId IS NULL

                  -- Organizational filters (only applied when value is provided)
                  AND (@DivisionCode       IS NULL OR d.DivisionCode       = @DivisionCode)
                  AND (@DepartmentCode     IS NULL OR d.DepartmentCode     = @DepartmentCode)
                  AND (@SubDepartmentCode  IS NULL OR d.SubDepartmentCode  = @SubDepartmentCode)
                  AND (@BusinessDomainCode IS NULL OR d.BusinessDomainCode = @BusinessDomainCode)

                  -- Only documents that are currently in Draft state (latest state = 1)
                  AND (
                    SELECT dsh.ToStateId
                    FROM DocumentStateHistory dsh
                    WHERE dsh.CompanyId  = d.CompanyId
                      AND dsh.DocumentId = d.Id
                    ORDER BY dsh.ChangedAt DESC, dsh.Id DESC
                    LIMIT 1
                  ) = 1   -- Draft

                ORDER BY dr.RequestNumber DESC;   -- most recent requests first (common preference)
                ";

            var result = await _common.QueryAsync<dynamic>(sql, parameters);

            return result ?? Enumerable.Empty<dynamic>();  // never return null list

        }
        catch (Exception ex)
        {
            throw ex;
        }
    }

    // The Distribution List and Document Users behind a set of documents, in the shapes the two
    // grids on screen read (DRDistributionList and DRUsersComponent). Shared by the
    // Draft/Reverted list and by get-draft-by-request so the same document cannot come back
    // looking different depending on which screen asked for it.
    private async Task<(List<DistributionListReadDto> Roles, List<DocumentRequestUserDistribution> Users)>
        LoadDocumentDistributionsAsync(int companyId, int[] documentIds, bool preferStagedRevisionList = true)
    {
        if (documentIds.Length == 0)
            return (new List<DistributionListReadDto>(), new List<DocumentRequestUserDistribution>());

        var roleDistributions = (await _common.QueryAsync<DistributionListReadDto>(@"
            SELECT dl.Id, dl.CompanyId, dl.DocumentId AS DocumentRequestId, dl.RoleId,
                   dl.DistributionType AS DistributionTypeId,
                   dl.DivisionCode, dl.DepartmentCode, dl.SubDepartmentCode, dl.BusinessDomainCode,
                   r.Name AS Role,
                   div.Name AS Division,
                   dep.Name AS Department,
                   subd.Name AS SubDepartment,
                   bd.Name AS BusinessDomain,
	                   dt.Name AS DistributionType
               FROM " + (preferStagedRevisionList ? RoleDistributionsToShow : "DocumentRoleDistributions") + @" dl
                    LEFT JOIN tblsetupsdetail div ON div.sdlid::text = dl.DivisionCode AND div.smsid = 70
                    LEFT JOIN tblsetupsdetail dep ON dep.sdlid::text = dl.DepartmentCode AND dep.smsid = 84
                    LEFT JOIN tblsetupsdetail subd ON subd.sdlid::text = dl.SubDepartmentCode AND subd.smsid = 24
                    LEFT JOIN BusinessDomains bd ON dl.BusinessDomainCode = bd.Code
                    LEFT JOIN Companies c ON dl.CompanyId = c.Id
                    LEFT JOIN tblsetupsdetail r ON dl.RoleId = r.sdlid AND r.CompanyId = dl.CompanyId
		                LEFT JOIN DistributionTypes dt ON dl.DistributionType = dt.Id
            WHERE dl.CompanyId = @CompanyId
            AND dl.DocumentId = ANY(@DocumentIds);",
            new { CompanyId = companyId, DocumentIds = documentIds })).ToList();

        var userDistributions = (await _common.QueryAsync<DocumentRequestUserDistribution>(@"
            SELECT drd.Id, drd.CompanyId, drd.DocumentId AS DocumentRequestId, drd.EmployeeCode,
            drd.RoleId, drd.DivisionCode, drd.DepartmentCode, drd.SubDepartmentCode, drd.BusinessDomainCode,
            LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' ||COALESCE(e.midname, '') || ' ' || COALESCE(e.lastname, ''))) AS EmployeeName,
            COALESCE(des.name, des_fallback.name) AS Designation, r.name AS Role
            FROM " + (preferStagedRevisionList ? UserDistributionsToShow : "DocumentUserDistributions") + @" drd
            LEFT JOIN tblEmployee e on LPAD(drd.EmployeeCode::text, 9, '0') = e.empCode AND e.CompanyId = @CompanyId
            INNER JOIN TblEmpJobProfile ejp ON e.empid = ejp.empid AND COALESCE(ejp.active, TRUE) = TRUE AND ejp.CompanyId = @CompanyId
            LEFT JOIN tblsetupsdetail des ON ejp.dsgid = des.sdlid AND des.CompanyId = @CompanyId
            LEFT JOIN tblsetupsdetail des_fallback ON e.dsgid = des_fallback.sdlid AND des_fallback.CompanyId = @CompanyId
            LEFT JOIN tblsetupsdetail r ON ejp.roleid = r.sdlid AND r.CompanyId = @CompanyId
            WHERE drd.CompanyId = @CompanyId
            -- Only users picked in the Document Users grid are returned. Employees
            -- auto-expanded from the Distribution List carry a NULL RoleId, and DRUsersComponent
            -- skips those on purpose (it groups its rows by Role + Cabinet) -- so shipping them
            -- meant transferring thousands of rows per document that the screen then discarded.
            -- Measured on this data: one document sent 3,183 users and the grid used 1.
            AND drd.RoleId IS NOT NULL
            AND drd.DocumentId = ANY(@DocumentIds);",
            new { CompanyId = companyId, DocumentIds = documentIds })).ToList();

        return (roleDistributions, userDistributions);
    }

    // Document Users and Distribution List for the Preview screen, shaped for read-only tables. pending = the version still
    // being prepared (what the approver or author works on), so the revision's proposed list when one is waiting; otherwise
    // the list of the version in force.
    public async Task<DocumentPreviewListsDto> GetDocumentPreviewListsAsync(int documentId, bool pending)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int companyId = int.Parse(_CompanyId);

        var (roles, users) = await LoadDocumentDistributionsAsync(companyId, new[] { documentId }, preferStagedRevisionList: pending);

        return new DocumentPreviewListsDto
        {
            DistributionList = await RoleCabinetMappingQueries.CollapseAnyRoleGroupsAsync(
                _common, companyId, roles.Where(x => x.DocumentRequestId == documentId).ToList()),
            UserList = await GroupUsersByRoleAsync(companyId, users.Where(x => x.DocumentRequestId == documentId).ToList())
        };
    }

    // The same two lists for a document REQUEST (Preview from the request screens): they are on the request's own tables until
    // the request is approved and they are promoted onto the document.
    public async Task<DocumentPreviewListsDto> GetRequestPreviewListsAsync(int requestId)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int companyId = int.Parse(_CompanyId);

        var roles = (await _common.QueryAsync<DistributionListReadDto>(@"
            SELECT dl.Id, dl.CompanyId, dl.DocumentRequestId, dl.RoleId, dl.DistributionTypeId,
                   dl.DivisionCode, dl.DepartmentCode, dl.SubDepartmentCode, dl.BusinessDomainCode,
                   r.Name AS Role, div.Name AS Division, dep.Name AS Department, subd.Name AS SubDepartment,
                   bd.Name AS BusinessDomain, dt.Name AS DistributionType
            FROM DocumentRequestRoleDistributions dl
                 LEFT JOIN tblsetupsdetail div ON div.sdlid::text = dl.DivisionCode AND div.smsid = 70
                 LEFT JOIN tblsetupsdetail dep ON dep.sdlid::text = dl.DepartmentCode AND dep.smsid = 84
                 LEFT JOIN tblsetupsdetail subd ON subd.sdlid::text = dl.SubDepartmentCode AND subd.smsid = 24
                 LEFT JOIN BusinessDomains bd ON dl.BusinessDomainCode = bd.Code
                 LEFT JOIN tblsetupsdetail r ON dl.RoleId = r.sdlid AND r.CompanyId = dl.CompanyId
                 LEFT JOIN DistributionTypes dt ON dl.DistributionTypeId = dt.Id
            WHERE dl.CompanyId = @CompanyId AND dl.DocumentRequestId = @RequestId;",
            new { CompanyId = companyId, RequestId = requestId })).ToList();

        // Only the employees picked in the Document Users grid carry a RoleId (the ones expanded from the Distribution List do not).
        var users = (await _common.QueryAsync<DocumentRequestUserDistribution>(@"
            SELECT drd.Id, drd.CompanyId, drd.DocumentRequestId, drd.EmployeeCode,
                   drd.RoleId, drd.DivisionCode, drd.DepartmentCode, drd.SubDepartmentCode, drd.BusinessDomainCode
            FROM DocumentRequestUserDistributions drd
            WHERE drd.CompanyId = @CompanyId AND drd.DocumentRequestId = @RequestId AND drd.RoleId IS NOT NULL;",
            new { CompanyId = companyId, RequestId = requestId })).ToList();

        return new DocumentPreviewListsDto
        {
            DistributionList = await RoleCabinetMappingQueries.CollapseAnyRoleGroupsAsync(_common, companyId, roles),
            UserList = await GroupUsersByRoleAsync(companyId, users)
        };
    }

    // The Document Users the way the screen's own grid shows them: one row per Role + cabinet that was picked
    // (Division, Department, Sub Department, Role), with how many employees were selected under it -- not one row
    // per employee.
    private async Task<List<DocumentPreviewUserRoleDto>> GroupUsersByRoleAsync(int companyId, List<DocumentRequestUserDistribution> users)
    {
        var groups = users
            .Where(u => u.RoleId.HasValue)
            .GroupBy(u => new
            {
                RoleId = u.RoleId!.Value,
                Division = u.DivisionCode ?? "",
                Department = u.DepartmentCode ?? "",
                SubDepartment = u.SubDepartmentCode ?? ""
            })
            .ToList();
        if (groups.Count == 0) return new List<DocumentPreviewUserRoleDto>();

        var cabinetCodes = groups
            .SelectMany(g => new[] { g.Key.Division, g.Key.Department, g.Key.SubDepartment })
            .Where(c => c.Length > 0).Distinct().ToArray();
        var cabinetNames = cabinetCodes.Length == 0
            ? new Dictionary<string, string>()
            : (await _common.QueryAsync<dynamic>(@"
                SELECT sdlid::text AS code, name FROM tblsetupsdetail
                WHERE smsid IN (70, 84, 24) AND sdlid::text = ANY(@Codes);",
                new { Codes = cabinetCodes }))
                .GroupBy(r => (string)r.code).ToDictionary(g => g.Key, g => (string)g.First().name);

        var roleNames = (await _common.QueryAsync<dynamic>(@"
            SELECT sdlid AS id, name FROM tblsetupsdetail
            WHERE CompanyId = @CompanyId AND sdlid = ANY(@RoleIds);",
            new { CompanyId = companyId, RoleIds = groups.Select(g => g.Key.RoleId).Distinct().ToArray() }))
            .GroupBy(r => (int)r.id).ToDictionary(g => g.Key, g => (string)g.First().name);

        string Name(string code) => code.Length > 0 && cabinetNames.TryGetValue(code, out var n) ? n : "";

        return groups.Select(g => new DocumentPreviewUserRoleDto
        {
            Division = Name(g.Key.Division),
            Department = Name(g.Key.Department),
            SubDepartment = Name(g.Key.SubDepartment),
            // RoleId 0 is the Document Users grid's "All" (every role of the unit); a blank Division / Department / Sub Department above reads "All" too.
            Role = g.Key.RoleId == 0 ? "All" : roleNames.TryGetValue(g.Key.RoleId, out var rn) ? rn : "",
            SelectedEmployees = g.Select(u => u.EmployeeCode).Distinct().Count()
        }).ToList();
    }

    public async Task<IEnumerable<dynamic>> GetDraftDocumentByRequestAsync(int requestId)
    {
        try
        {
            string CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            //var clientIp = _clientContextService.GetClientIP();
            //var prefix = _utilities.GetPrefix(clientIp);
            //var userId = _utilities.GetUserid(prefix);


            var result = await _common.QueryAsync<dynamic>(@"
                SELECT 
                d.Id AS DocumentId,
                d.Title,
                d.DivisionCode,
                d.DepartmentCode,
                d.SubDepartmentCode,
                d.BusinessDomainCode,
                d.NextReviewDate,
                dr.RequestNumber,
                dv.Version,
                dv.Content,
                dr.DraftFileURL
            FROM DocumentRequests dr
            INNER JOIN Documents d
                ON d.CompanyId = dr.CompanyId
                AND d.Id = dr.DocumentId
            INNER JOIN DocumentVersions dv
                ON dv.CompanyId = d.CompanyId
                AND dv.DocumentId = d.Id
                AND dv.VersionType = 1  -- Draft Version
            WHERE dr.CompanyId = @CompanyId
              AND dr.Id = @RequestId
              -- Fixed: Ensure the single latest state record is exactly 'Draft' (1)
              AND (
                  SELECT dsh.ToStateId
                  FROM DocumentStateHistory dsh
                  WHERE dsh.CompanyId = d.CompanyId
                    AND dsh.DocumentId = d.Id
                  ORDER BY dsh.ChangedAt DESC, dsh.Id DESC
                  LIMIT 1
              ) = 1; -- Draft Status ID "
            , new { CompanyId = int.Parse(CompanyId), RequestId = requestId });

            if (result == null)
                throw new Exception("Draft document not available for finalization.");

            // Whoever raised the Request filled in Document Users and a Distribution List, and
            // approving it promoted both onto this Document. They belong in this response: the
            // person finalizing the document is the one who has to confirm them, and until now
            // the screen had nothing to show and nothing to edit.
            var rows = result.ToList();
            if (rows.Count == 0)
                return rows;

            var documentIds = rows
                .Select(r => (int)((IDictionary<string, object>)r)["documentid"])
                .Distinct()
                .ToArray();

            var (roleDistributions, userDistributions) =
                await LoadDocumentDistributionsAsync(int.Parse(CompanyId), documentIds);

            // Submitting a document expands an "Any role" pick into one row per role; collapsing
            // them back makes the grid show the single "Any" row the person actually chose --
            // the same treatment GetMyDraftDocumentsAsync gives it.
            var hydrated = new List<dynamic>();
            foreach (var row in rows)
            {
                var source = (IDictionary<string, object>)row;
                var documentId = (int)source["documentid"];

                // Rebuilt as an ExpandoObject rather than written back into the Dapper row, so
                // every key the screen already reads keeps its exact name and casing.
                IDictionary<string, object?> hydratedRow = new System.Dynamic.ExpandoObject();
                foreach (var pair in source)
                    hydratedRow[pair.Key] = pair.Value;

                hydratedRow["DistributionList"] = await RoleCabinetMappingQueries.CollapseAnyRoleGroupsAsync(
                    _common, int.Parse(CompanyId),
                    roleDistributions.Where(x => x.DocumentRequestId == documentId).ToList());
                hydratedRow["UserList"] = userDistributions
                    .Where(x => x.DocumentRequestId == documentId).ToList();

                hydrated.Add(hydratedRow);
            }

            return hydrated;


        }
        catch (Exception ex)
        {
            throw ex;
        }
    }


    public async Task<PaginationResult<AllDocumentDto>> GetDocumentByStatusAsync(GetDocumentDto input)
    {
        try
        {

            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            //var prefix = _utilities.GetPrefix(clientIp);
            //var userId = _utilities.GetUserid(prefix);
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            var whereClause = "WHERE 1=1";

            // Search
            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@"
                AND (
                    UPPER(Title) LIKE '%{search}%'
                    OR UPPER(DocumentNumber) LIKE '%{search}%'
                )";
            }

            // Sorting (whitelisted to avoid SQL Injection)
            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "TITLE" => "Title",
                "DOCUMENTNUMBER" => "DocumentNumber",
                "CREATEDAT" => "CreatedAt",
                "CREATEDBY" => "CreatedBy",
                "LASTMODIFIEDAT" => "LastModifiedAt",
                "LASTMODIFIEDBY" => "LastModifiedBy",
                // The My Approvals - Documents grid sorts by its own column ids, none of which used to be recognised here -- every
                // header click fell through to the default and the order never changed. Each maps to the function's column that
                // the grid column shows. Request Type is computed in the grid from ActivityTypeCode (DRT-0002 Revision,
                // DRT-0003 Obsoletion, anything else a New Document), so it sorts by that same wording.
                "REQUESTTYPE" => "CASE ActivityTypeCode WHEN 'DRT-0002' THEN 'Revision' WHEN 'DRT-0003' THEN 'Obsoletion' ELSE 'New Document' END",
                "DOCUMENTTYPE" => "DocumentType",
                "DOCUMENTID" => "Id",
                "DOCUMENTNAME" => "Title",
                "COMPANY" => "Company",
                "PROPOSEDDOCUMENTNUMBER" => "DocumentNumber",
                "PROPOSEDVERSIONNUMBER" => "ProposedVersionNumber",
                "DIVISION" => "Division",
                "DEPARTMENT" => "Department",
                "SUBDEPARTMENT" => "SubDepartment",
                "BUSINESSDOMAIN" => "BusinessDomain",
                "DATEOFCREATION" => "CreatedAt",
                "REQUESTCREATEDBY" => "RequestCreatedBy",
                "REQUESTCREATEDON" => "RequestCreatedAt",
                "PREVIOUSVERSIONCREATEDBY" => "PreviousVersionCreatedBy",
                "PREVIOUSVERSIONCREATEDON" => "PreviousVersionCreatedOn",
                // No column asked for: newest approval first, by when the approval started -- not by the document's own creation
                // date. A Revision / Obsoletion runs on an OLD document, so ordering by its CreatedAt left a request sent today
                // at the bottom of the list.
                _ => "StartedAt"
            };

            string sortDirection = input.SortBy?.ToUpper() == "DESC" ? "DESC" : "ASC";

            int offset = (input.PageNumber - 1) * input.PageSize;

            var dataSql = $@"SELECT * FROM fn_get_my_inbox_documents(
                    @CompanyId,
                    @UserId,
                    @RequestStatus,
                    @DivisionCode,
                    @DepartmentCode,
                    @SubDepartmentCode,
                    @BusinessDomainCode,
                    @DocumentTypeCode
                )
                {whereClause}
                ORDER BY {sortColumn} {sortDirection}
                OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            var countSql = $@"SELECT COUNT(1) FROM fn_get_my_inbox_documents(
                    @CompanyId,
                    @UserId,
                    @RequestStatus,
                    @DivisionCode,
                    @DepartmentCode,
                    @SubDepartmentCode,
                    @BusinessDomainCode,
                    @DocumentTypeCode
                ) {whereClause};";

            var queryParams = new
            {
                CompanyId,
                UserId = empCode,
                input.RequestStatus,
                input.DivisionCode,
                input.DepartmentCode,
                input.SubDepartmentCode,
                input.BusinessDomainCode,
                input.DocumentTypeCode
            };

            var requests = (await _common.QueryAsync<AllDocumentDto>(dataSql, queryParams)).ToList();
            var totalCount = await _common.ExecuteScalarAsync<int>(countSql, queryParams);

            // The column on this screen is "Proposed Document Number", and a document under
            // approval has not been issued one yet (BL-001 issues it on final approval). It showed
            // blank to the very person being asked to approve it. The list comes from a Postgres
            // function, so the proposal is filled in here, from the generator that will issue the
            // real number.
            var proposed = await ProposeDocumentNumbersAsync(
                CompanyId, requests.Where(r => string.IsNullOrWhiteSpace(r.DocumentNumber)).Select(r => r.Id));

            foreach (var row in requests)
                if (string.IsNullOrWhiteSpace(row.DocumentNumber) && proposed.TryGetValue(row.Id, out var number))
                    row.DocumentNumber = number;

            if (!requests.Any())
                return new PaginationResult<AllDocumentDto>
                {
                    Items = new List<AllDocumentDto>(),
                    TotalCount = 0
                };
            //-------------------------------------------------
            // 2️⃣ Extract Ids
            //-------------------------------------------------

            var requestIds = requests.Select(x => x.Id).ToArray();

            //-------------------------------------------------
            // 3️⃣ Get Role Distributions
            //-------------------------------------------------

            // requestIds here are actually Document ids (fn_get_my_inbox_documents' "id" column is
            // Documents.Id -- confirmed via the function definition). This used to join against
            // DocumentRequestRoleDistributions/DocumentRequestUserDistributions on
            // DocumentRequestId, which are Request-scoped tables keyed by an unrelated id space --
            // for any document not coincidentally sharing an id with its originating Request, that
            // join silently matched nothing, leaving DistributionList/UserList empty. Fixed to
            // join the Document-scoped tables (DocumentRoleDistributions/DocumentUserDistributions,
            // keyed by DocumentId -- the same tables InsertDocumentDistributionsAsync and
            // CreateDocumentFromApprovedRequestAsync's own promotion step write to) instead.
            // Aliased back to DocumentRequestId/DistributionTypeId so the existing DTOs/mapping
            // below (shared with the Request-scoped call sites of these same DTOs) don't change.
            var roleDistributions = (await _common.QueryAsync<DistributionListReadDto>(@"
                SELECT dl.Id, dl.CompanyId, dl.DocumentId AS DocumentRequestId, dl.RoleId,
                       dl.DistributionType AS DistributionTypeId,
                       dl.DivisionCode, dl.DepartmentCode, dl.SubDepartmentCode, dl.BusinessDomainCode,
                       r.Name AS Role,
                       dl.IsRetrieved, dl.RetrievedAt,
                       -- RetrievedBy is an employee CODE (DocumentComponent.MarkDistributionRetrievedAsync
                       -- writes it from GetEmpCodeForHCMS, same as every other *By column in this
                       -- file) -- resolved to a display name here the same way CreatedBy/
                       -- LastModifiedBy already are everywhere else, instead of leaving the raw
                       -- code for the Distribution List grid/modal to show as-is.
                       COALESCE(
                           NULLIF(LTRIM(RTRIM(COALESCE(rbemp.firstname, '') || ' ' || COALESCE(rbemp.midname, '') || ' ' || COALESCE(rbemp.lastname, ''))), ''),
                           dl.RetrievedBy
                       ) AS RetrievedBy,
                       div.Name AS Division,
                       dep.Name AS Department,
                       subd.Name AS SubDepartment,
                       bd.Name AS BusinessDomain,
	                   dt.Name AS DistributionType
                   FROM " + RoleDistributionsToShow + @" dl
                        LEFT JOIN tblsetupsdetail div ON div.sdlid::text = dl.DivisionCode AND div.smsid = 70
                        LEFT JOIN tblsetupsdetail dep ON dep.sdlid::text = dl.DepartmentCode AND dep.smsid = 84
                        LEFT JOIN tblsetupsdetail subd ON subd.sdlid::text = dl.SubDepartmentCode AND subd.smsid = 24
                        LEFT JOIN BusinessDomains bd ON dl.BusinessDomainCode = bd.Code
                        LEFT JOIN Companies c ON dl.CompanyId = c.Id
                        LEFT JOIN tblsetupsdetail r ON dl.RoleId = r.sdlid AND r.CompanyId = dl.CompanyId
		                LEFT JOIN DistributionTypes dt ON dl.DistributionType = dt.Id
                        LEFT JOIN public.tblEmployee rbemp ON LTRIM(RTRIM(rbemp.empcode::text), '0') = LTRIM(RTRIM(dl.RetrievedBy::text), '0')
                WHERE dl.CompanyId = @CompanyId
                AND dl.DocumentId = ANY(@RequestIds);",
                new
                {
                    CompanyId = CompanyId,
                    RequestIds = requestIds
                })).ToList();

            //-------------------------------------------------
            // 4️⃣ Get User Distributions
            //-------------------------------------------------

            // Same fix as above -- DocumentUserDistributions (Document-scoped, keyed by
            // DocumentId) instead of DocumentRequestUserDistributions (Request-scoped).
            var userDistributions = (await _common.QueryAsync<DocumentRequestUserDistribution>(@"
                SELECT drd.Id, drd.CompanyId, drd.DocumentId AS DocumentRequestId, drd.EmployeeCode,
                drd.RoleId, drd.DivisionCode, drd.DepartmentCode, drd.SubDepartmentCode, drd.BusinessDomainCode,
                LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' ||COALESCE(e.midname, '') || ' ' || COALESCE(e.lastname, ''))) AS EmployeeName,
                COALESCE(des.name, des_fallback.name) AS Designation, r.name AS Role
                FROM " + UserDistributionsToShow + @" drd
                LEFT JOIN tblEmployee e on LPAD(drd.EmployeeCode::text, 9, '0') = e.empCode AND e.CompanyId = @CompanyId
                INNER JOIN TblEmpJobProfile ejp ON e.empid = ejp.empid AND COALESCE(ejp.active, TRUE) = TRUE AND ejp.CompanyId = @CompanyId
                LEFT JOIN tblsetupsdetail des ON ejp.dsgid = des.sdlid AND des.CompanyId = @CompanyId
                LEFT JOIN tblsetupsdetail des_fallback ON e.dsgid = des_fallback.sdlid AND des_fallback.CompanyId = @CompanyId
                LEFT JOIN tblsetupsdetail r ON ejp.roleid = r.sdlid AND r.CompanyId = @CompanyId
                WHERE drd.CompanyId = @CompanyId
                -- Only users picked in the Document Users grid are returned. Employees
                -- auto-expanded from the Distribution List carry a NULL RoleId, and DRUsersComponent
                -- skips those on purpose (it groups its rows by Role + Cabinet) -- so shipping them
                -- meant transferring thousands of rows per document that the screen then discarded.
                -- Measured on this data: one document sent 3,183 users and the grid used 1.
                AND drd.RoleId IS NOT NULL
                AND drd.DocumentId = ANY(@RequestIds);",
                new
                {
                    CompanyId = CompanyId,
                    RequestIds = requestIds
                })).ToList();

            //-------------------------------------------------
            // 5️⃣ Map Distributions Into Each Request
            //-------------------------------------------------

            // See DMSUtilities.CollapseAnyRoleGroups -- a document whose originating Request was
            // already submitted (and possibly Reverted/reworked since) has its "Any role" picks
            // already expanded into concrete rows; this restores that intent for display.
            foreach (var request in requests)
            {
                var rawDistributionList = roleDistributions
                    .Where(x => x.DocumentRequestId == request.Id)
                    .Select(x => new DistributionListReadDto
                    {
                        Id = x.Id,
                        DocumentRequestId = x.DocumentRequestId,
                        CompanyId = x.CompanyId,
                        Company = x.Company,
                        RoleId = x.RoleId,
                        Role = x.Role,
                        DistributionTypeId = x.DistributionTypeId,
                        DistributionType = x.DistributionType,
                        Division = x.Division,
                        DivisionCode = x.DivisionCode,
                        Department = x.Department,
                        DepartmentCode = x.DepartmentCode,
                        SubDepartment = x.SubDepartment,
                        SubDepartmentCode = x.SubDepartmentCode,
                        BusinessDomain = x.BusinessDomain,
                        BusinessDomainCode = x.BusinessDomainCode,
                        IsRetrieved = x.IsRetrieved,
                        RetrievedAt = x.RetrievedAt,
                        RetrievedBy = x.RetrievedBy,
                    }).ToList();
                request.DistributionList = await RoleCabinetMappingQueries.CollapseAnyRoleGroupsAsync(_common, CompanyId, rawDistributionList);

                request.UserList = userDistributions
                    .Where(x => x.DocumentRequestId == request.Id)
                    .ToList();
            }

            return new PaginationResult<AllDocumentDto>
            {
                Items = requests,
                TotalCount = totalCount
            };

        }
        catch (Exception ex)
        {
            throw ex;
        }
    }




    // Misc Policies > Authorization Policy decides who may authorize a document: the type must have an active
    // policy that requires authorization, and the person must be the Authorizing Authority it names. Without
    // one, nobody sees the document on the Authorization screen or can authorize it. @AuthEmpCode is the caller.
    private const string AuthorizingAuthorityPolicySql = @"EXISTS (
                      SELECT 1 FROM DocumentTrainingAuthorizations pol
                      WHERE pol.CompanyId = doc.CompanyId
                        AND pol.DocumentTypeCode = doc.DocumentTypeCode
                        AND pol.IsActive = TRUE AND pol.IsDeleted = FALSE
                        AND pol.AuthorizationRequired = TRUE
                        AND LTRIM(RTRIM(pol.AuthorizingUserId::text), '0') = LTRIM(RTRIM(@AuthEmpCode::text), '0'))";

    public async Task<PaginationResult<dynamic>> GetPendingAuthorizationsAsync(GetPendingAuthorization input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            int CompanyId = int.Parse(_CompanyId);
            string stateFilter = "";
            if (input.ActionType.ToUpper() == "REJECTED")
            {
                stateFilter = "IN ('REJECTED')";
            }
            else
            {
                stateFilter = input.IsAuthorized ? "IN ('EFFECTIVE', 'AUTHORIZED')" : "IN ('APPROVED', 'AUTHORIZATION_PENDING')";
            }
            // Architecture Note: A document is pending final authorization if it is fully approved,
            // AND (if training is applicable) training has been verified (ReadyForAuthorization = TRUE).
            var whereClause = $@"
                WHERE doc.CompanyId = @CompanyId 
                  AND doc.IsDeleted = FALSE
                  AND (
                      SELECT ds.Code 
                      FROM DocumentStateHistory dsh 
                      JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                      WHERE dsh.DocumentId = doc.Id 
                      ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                  ) {stateFilter}
                  AND (
                      tr.Id IS NULL OR tr.ReadyForAuthorization = TRUE
                  )
                  -- An Obsoletion retires a document; it has no content to train anyone on and
                  -- nothing to authorize (FSD 4.1.3 assigns it no users, and neither Process Map
                  -- has a training or authorization step after QA approval). It must never be
                  -- listed here.
                  AND COALESCE((SELECT d2.ActivityTypeCode FROM Documents d2 WHERE d2.Id = doc.Id), '') <> 'DRT-0003'";

            // The Pending tab is the authorizer's work queue, so it is limited to documents this person
            // is the Authorizing Authority for. (Authorized / Rejected stay a record of what happened.)
            if (input.ActionType.ToUpper() != "REJECTED" && !input.IsAuthorized)
                whereClause += " AND " + AuthorizingAuthorityPolicySql;

            if (!string.IsNullOrWhiteSpace(input.DivisionCode))
                whereClause += " AND doc.DivisionCode = @DivisionCode";
            if (!string.IsNullOrWhiteSpace(input.DepartmentCode))
                whereClause += " AND doc.DepartmentCode = @DepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.SubDepartmentCode))
                whereClause += " AND doc.SubDepartmentCode = @SubDepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.BusinessDomainCode))
                whereClause += " AND doc.BusinessDomainCode = @BusinessDomainCode";
            if (!string.IsNullOrWhiteSpace(input.DocumentTypeCode))
                whereClause += " AND doc.DocumentTypeCode = @DocumentTypeCode";


            // FSD UC-30 Extension: Filter View for SOP vs Other Documents
            if (!string.IsNullOrWhiteSpace(input.DocumentCategoryFilter))
            {
                if (input.DocumentCategoryFilter.ToUpper() == "SOP" || input.DocumentCategoryFilter.ToUpper() == "1")
                {
                    whereClause += " AND UPPER(doc.DocumentType) = 'SOP'";
                }
                else if (input.DocumentCategoryFilter.ToUpper() == "OTHER" || input.DocumentCategoryFilter.ToUpper() == "2")
                {
                    whereClause += " AND UPPER(doc.DocumentType) != 'SOP'";
                }
            }

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
            }

            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "DOCUMENTNUMBER" => "sub.DocumentNumber",
                "TITLE" => "sub.Title",
                "CREATEDAT" => "sub.CreatedAt",
                "CREATEDBY" => "sub.CreatedBy",
                "LASTMODIFIEDAT" => "sub.LastModifiedAt",
                "LASTMODIFIEDBY" => "sub.LastModifiedBy",
                _ => "sub.CreatedAt"
            };

            string sortDirection = input.SortBy?.ToUpper() == "ASC" ? "ASC" : "DESC";
            int offset = (input.PageNumber - 1) * input.PageSize;

            // Total count is derived from this same query (COUNT(*) OVER(), attached to every
            // returned row) instead of a separate countSql -- countSql's simplified joins don't
            // match dataSql's DISTINCT/join set closely enough to be trusted as the same count.
            // The DISTINCT dedup happens in the inner subquery *before* COUNT(*) OVER() runs in
            // the outer query, so the count reflects the same de-duplicated row set as Items,
            // not the pre-DISTINCT (possibly fanned-out) join result.
            string dataSql = $@"
                SELECT sub.*, COUNT(*) OVER() AS TotalCount
                FROM (
                    SELECT DISTINCT
                        doc.* ,
                        -- Vw_Documents.Version/VersionContent prefer the still-Effective version
                        -- over a pending Draft (correct for View Approved Documents, wrong here):
                        -- a document sitting in APPROVED/AUTHORIZATION_PENDING is about to have
                        -- ITS pending Draft version authorised and promoted -- that's the version
                        -- number this screen must show, not the one about to be superseded.
                        -- Reported live: this screen showed 1.0 for IT-II-SOP-011's revision
                        -- (document 253), which was already sitting at pending version 2.1. Same
                        -- fix as GetApprovedRevisionObsoletionRequestsAsync. Falls back to
                        -- Vw_Documents' own resolution when there is no pending Draft row (a
                        -- document that has never been revised only ever had one version).
                        COALESCE(pendingdv.Version, doc.Version) AS PendingVersion,
                        COALESCE(pendingdv.Content, doc.VersionContent) AS PendingVersionContent,
                        -- A Document Type with no training policy (a Policy, say) has no trainees and
                        -- therefore no mode -- the column read as if something were missing. Say so.
                        -- A type that DOES require training and has no mode stays blank: that is a gap
                        -- worth seeing, not something to label as fine.
                        CASE
                            WHEN dut.TrainingMode IS NOT NULL THEN dut.TrainingMode
                            WHEN COALESCE((SELECT tp.TrainingRequired FROM TrainingPolicies tp
                                           WHERE tp.CompanyId = doc.CompanyId
                                             AND tp.DocumentTypeCode = doc.DocumentTypeCode
                                             AND tp.IsActive = TRUE
                                           LIMIT 1), FALSE) THEN NULL
                            ELSE 'Not Required'
                        END AS TrainingMode,
                        tr.TrainingProofURL,
                        LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' ||COALESCE(e.midname, '') || ' ' || COALESCE(e.lastname, ''))) AS Initiator,
                        (SELECT COUNT(1) FROM DocumentUserTraining dut WHERE dut.DocumentId = doc.Id AND dut.IsDeleted = FALSE) AS TotalAssigned,
                        (SELECT COUNT(1) FROM DocumentUserTraining dut WHERE dut.DocumentId = doc.Id AND dut.TrainingStatus = 1 AND dut.IsDeleted = FALSE) AS TotalCompleted,
                        (SELECT COALESCE(AVG(AssessmentScore), 0) FROM DocumentUserTraining dut WHERE dut.DocumentId = doc.Id AND dut.TrainingStatus = 1 AND dut.IsDeleted = FALSE) AS AverageScore,
                        prevver.CreatedAt AS PreviousVersionCreatedOn,
                        COALESCE(
                            NULLIF(LTRIM(RTRIM(COALESCE(prevemp.firstname, '') || ' ' || COALESCE(prevemp.midname, '') || ' ' || COALESCE(prevemp.lastname, ''))), ''),
                            prevver.CreatedBy
                        )::character varying AS PreviousVersionCreatedBy

                    FROM VW_Documents doc
                    LEFT JOIN LATERAL (
                        SELECT v.Version, v.Content
                        FROM DocumentVersions v
                        WHERE v.DocumentId = doc.Id
                          AND v.CompanyId = doc.CompanyId
                          AND v.VersionType = 1
                          AND COALESCE(v.IsDeleted, FALSE) = FALSE
                        ORDER BY v.Id DESC
                        LIMIT 1
                    ) pendingdv ON TRUE
                    LEFT JOIN DocumentTraining tr ON tr.DocumentId = doc.Id AND tr.IsActive = TRUE
                    LEFT JOIN (
                            SELECT
                                DocumentId,
                                MAX(TrainingProofURL) AS TrainingProofURL,
                                CASE
                                    -- Check if both IDs (1 and 2) exist for the same document
                                    WHEN COUNT(DISTINCT TrainingMode) > 1
                                         AND SUM(CASE WHEN TrainingMode = 2 THEN 1 ELSE 0 END) > 0
                                         AND SUM(CASE WHEN TrainingMode = 1 THEN 1 ELSE 0 END) > 0
                                         THEN 'Classroom/Online'
                                    -- Map single numeric IDs back to their corresponding text names
                                    WHEN MAX(TrainingMode) = 1 THEN 'Classroom'
                                    WHEN MAX(TrainingMode) = 2 THEN 'Online'
                                    ELSE NULL
                                END AS TrainingMode
                            FROM DocumentUserTraining
                            WHERE IsActive = TRUE
                            GROUP BY DocumentId
                        ) dut ON dut.DocumentId = doc.Id
                    LEFT JOIN tblEmployee e ON CAST(e.empId AS VARCHAR) = doc.CreatedBy  AND e.CompanyId = @CompanyId
                    -- Raw document row, needed for ParentDocumentId (VW_Documents may not expose it)
                    LEFT JOIN Documents rawdoc ON rawdoc.Id = doc.Id AND rawdoc.CompanyId = doc.CompanyId
                    -- The version before this one -- what this record supersedes.
                    --
                    -- Not merely the archived one: a version is only archived once its successor is authorised,
                    -- so while a revision is out for approval nothing is archived yet and the approver
                    -- deciding on it would see nothing. Ordering by version number and taking the second
                    -- answers the same at every stage, before and after authorisation.
                    --
                    -- Reverted attempts are skipped: one an approver sent back was never in force, so it is
                    -- not a predecessor and must not displace the release that is.
                    LEFT JOIN LATERAL (
                        SELECT v.CreatedAt, v.CreatedBy
                        FROM DocumentVersions v
                        WHERE v.DocumentId = doc.Id
                          AND v.CompanyId = doc.CompanyId
                          AND COALESCE(v.IsDeleted, FALSE) = FALSE
                          AND COALESCE(v.ArchiveReason, '') <> 'Reverted'
                        ORDER BY
                            CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                                 THEN split_part(v.Version, '.', 1)::int ELSE -1 END DESC,
                            CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                                 THEN split_part(v.Version, '.', 2)::int ELSE -1 END DESC,
                            v.Id DESC
                        OFFSET 1 LIMIT 1
                    ) prevver ON TRUE
                    LEFT JOIN public.tblEmployee prevemp ON LTRIM(RTRIM(prevemp.empcode::text), '0') = LTRIM(RTRIM(prevver.CreatedBy::text), '0')
                    {whereClause}
                ) sub
                ORDER BY {sortColumn} {sortDirection}
                OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            var queryParams = new
            {
                AuthEmpCode = _utilities.GetEmpCodeForHCMS(_utilities.GetEmpid(_clientContextService.GetClientIP()).ToString()),
                CompanyId = CompanyId,
                DivisionCode = input.DivisionCode,
                DepartmentCode = input.DepartmentCode,
                SubDepartmentCode = input.SubDepartmentCode,
                BusinessDomainCode = input.BusinessDomainCode,
                DocumentTypeCode = input.DocumentTypeCode
            };

            var items = (await _common.QueryAsync<dynamic>(dataSql, queryParams)).ToList();

            int totalCount = 0;
            if (items.Count > 0)
            {
                var firstRow = (IDictionary<string, object>)items[0];
                totalCount = Convert.ToInt32(firstRow["totalcount"]);
            }

            return new PaginationResult<dynamic>
            {
                Items = items,
                TotalCount = totalCount
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    public async Task<PendingAuthorizationCountsDto> GetPendingAuthorizationCountsAsync(GetPendingAuthorization input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            int CompanyId = int.Parse(_CompanyId);

            var whereClause = @"
                WHERE doc.CompanyId = @CompanyId 
                  AND doc.IsDeleted = FALSE
                  AND (
                      tr.Id IS NULL OR tr.ReadyForAuthorization = TRUE
                  )";

            if (!string.IsNullOrWhiteSpace(input.DivisionCode))
                whereClause += " AND doc.DivisionCode = @DivisionCode";
            if (!string.IsNullOrWhiteSpace(input.DepartmentCode))
                whereClause += " AND doc.DepartmentCode = @DepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.SubDepartmentCode))
                whereClause += " AND doc.SubDepartmentCode = @SubDepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.BusinessDomainCode))
                whereClause += " AND doc.BusinessDomainCode = @BusinessDomainCode";
            if (!string.IsNullOrWhiteSpace(input.DocumentTypeCode))
                whereClause += " AND doc.DocumentTypeCode = @DocumentTypeCode";

            if (!string.IsNullOrWhiteSpace(input.DocumentCategoryFilter))
            {
                if (input.DocumentCategoryFilter.ToUpper() == "SOP" || input.DocumentCategoryFilter.ToUpper() == "1")
                {
                    whereClause += " AND UPPER(doc.DocumentType) = 'SOP'";
                }
                else if (input.DocumentCategoryFilter.ToUpper() == "OTHER" || input.DocumentCategoryFilter.ToUpper() == "2")
                {
                    whereClause += " AND UPPER(doc.DocumentType) != 'SOP'";
                }
            }

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
            }

            // COUNT(DISTINCT doc.Id) FILTER (...), not COUNT(CASE WHEN ... THEN 1 END): the
            // DocumentTraining join below can fan a single document out into multiple rows
            // (more than one active DocumentTraining row for the same DocumentId), and a plain
            // COUNT(CASE WHEN...) counts each of those duplicate rows separately. The list query
            // (GetPendingAuthorizationsAsync) guards against the exact same fan-out with SELECT
            // DISTINCT; COUNT(DISTINCT doc.Id) is the equivalent guard for a bucketed count.
            string sql = $@"
                SELECT
                    COUNT(DISTINCT doc.Id) FILTER (WHERE (
                        SELECT ds.Code
                        FROM DocumentStateHistory dsh
                        JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                        WHERE dsh.DocumentId = doc.Id
                        ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                    ) IN ('APPROVED', 'AUTHORIZATION_PENDING') AND {AuthorizingAuthorityPolicySql}) AS PendingCount,

                    COUNT(DISTINCT doc.Id) FILTER (WHERE (
                        SELECT ds.Code
                        FROM DocumentStateHistory dsh
                        JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                        WHERE dsh.DocumentId = doc.Id
                        ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                    ) IN ('EFFECTIVE', 'AUTHORIZED')) AS AuthorizedCount,

                    COUNT(DISTINCT doc.Id) FILTER (WHERE (
                        SELECT ds.Code
                        FROM DocumentStateHistory dsh
                        JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                        WHERE dsh.DocumentId = doc.Id
                        ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                    ) IN ('REJECTED')) AS RejectedCount
                FROM VW_Documents doc
                LEFT JOIN DocumentTraining tr ON tr.DocumentId = doc.Id AND tr.IsActive = TRUE
                {whereClause};";

            var queryParams = new
            {
                AuthEmpCode = _utilities.GetEmpCodeForHCMS(_utilities.GetEmpid(_clientContextService.GetClientIP()).ToString()),
                CompanyId = CompanyId,
                DivisionCode = input.DivisionCode,
                DepartmentCode = input.DepartmentCode,
                SubDepartmentCode = input.SubDepartmentCode,
                BusinessDomainCode = input.BusinessDomainCode,
                DocumentTypeCode = input.DocumentTypeCode
            };

            var result = await _common.QuerySingleAsync<PendingAuthorizationCountsDto>(sql, queryParams);
            return result ?? new PendingAuthorizationCountsDto();
        }
        catch (Exception ex)
        {
            throw;
        }
    }


    public async Task<PaginationResult<dynamic>> GetDocumentsPendingApprovalAsync(GetDocumentsPendingApprovalDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            int CompanyId = int.Parse(_CompanyId);

            // UC-33: Filter to show only documents in the pipeline (Not Draft, Effective, Rejected, or Obsolete)
            var whereClause = @"
            WHERE doc.CompanyId = @CompanyId 
              AND doc.IsDeleted = FALSE
              AND (@DocumentTypeCode IS NULL OR @DocumentTypeCode = '' OR doc.DocumentTypeCode = @DocumentTypeCode)
              AND (@DivisionCode IS NULL OR @DivisionCode = '' OR doc.DivisionCode = @DivisionCode)
              AND (@DepartmentCode IS NULL OR @DepartmentCode = '' OR doc.DepartmentCode = @DepartmentCode)
              AND (@SubDepartmentCode IS NULL OR @SubDepartmentCode = '' OR doc.SubDepartmentCode = @SubDepartmentCode)
              AND (@BusinessDomainCode IS NULL OR @BusinessDomainCode = '' OR doc.BusinessDomainCode = @BusinessDomainCode)
              AND (
                  SELECT ds.Code 
                  FROM DocumentStateHistory dsh 
                  JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                  WHERE dsh.DocumentId = doc.Id 
                  ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
              ) NOT IN ('DRAFT', 'EFFECTIVE', 'CLOSED', 'REJECTED', 'OBSOLETE', 'OBSOLETED', 'REVISED')";

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
            }

            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "DOCUMENTNUMBER" => "doc.DocumentNumber",
                "TITLE" => "doc.Title",
                "CREATEDAT" => "doc.CreatedAt",
                "CREATEDBY" => "doc.CreatedBy",
                "LASTMODIFIEDAT" => "doc.LastModifiedAt",
                "LASTMODIFIEDBY" => "doc.LastModifiedBy",
                _ => "doc.CreatedAt"
            };

            string sortDirection = input.SortBy?.ToUpper() == "ASC" ? "ASC" : "DESC";
            int offset = (input.PageNumber - 1) * input.PageSize;

            string dataSql = $@"
            SELECT DISTINCT
                doc.*,
                dv.Version,
                (SELECT ds.Name 
                 FROM DocumentStateHistory dsh 
                 JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                 WHERE dsh.DocumentId = doc.Id 
                 ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1) AS CurrentStatus,
                -- Resolve the current workflow authority dynamically
                COALESCE(
                    (SELECT STRING_AGG(
                        COALESCE(LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' || COALESCE(e.lastname, ''))), r.Name, des.Name), ', '
                    )
                    FROM WorkflowExecutionSteps wes
                    LEFT JOIN tblEmployee e ON e.empcode = wes.AssignedUserId AND e.CompanyId = doc.CompanyId AND COALESCE(e.Active, 1) IN (1, 2)
                    LEFT JOIN tblsetupsdetail r ON r.sdlid = wes.AssignedRoleId  AND r.CompanyId = @CompanyId
                    LEFT JOIN tblsetupsdetail des ON des.sdlid = wes.AssignedDesignationId  AND des.CompanyId = @CompanyId
                    WHERE wes.WorkflowExecutionId = we.Id AND wes.IsActive = TRUE),
                    'Pending Training/Authorization'
                ) AS CurrentWorkflowAuthority,
                doc.CreatedAt,
                prevver.CreatedAt AS PreviousVersionCreatedOn,
                COALESCE(
                    NULLIF(LTRIM(RTRIM(COALESCE(prevemp.firstname, '') || ' ' || COALESCE(prevemp.midname, '') || ' ' || COALESCE(prevemp.lastname, ''))), ''),
                    prevver.CreatedBy
                )::character varying AS PreviousVersionCreatedBy
            FROM Vw_Documents doc
            LEFT JOIN DocumentTypes dt ON doc.DocumentTypeCode = dt.Code AND dt.CompanyId = doc.CompanyId
            LEFT JOIN LATERAL (
                SELECT Version FROM DocumentVersions
                WHERE DocumentId = doc.Id AND CompanyId = doc.CompanyId AND IsActive = TRUE
                ORDER BY CreatedAt DESC LIMIT 1
            ) dv ON TRUE
            LEFT JOIN WorkflowExecutions we ON we.EntityId = doc.Id AND we.CompanyId = doc.CompanyId AND we.EntityType = 'Document' AND we.Status = 'Running'
            -- Raw document row, needed for ParentDocumentId (Vw_Documents may not expose it)
            LEFT JOIN Documents rawdoc ON rawdoc.Id = doc.Id AND rawdoc.CompanyId = doc.CompanyId
            -- The version before this one -- what this record supersedes.
            --
            -- Not merely the archived one: a version is only archived once its successor is authorised,
            -- so while a revision is out for approval nothing is archived yet and the approver
            -- deciding on it would see nothing. Ordering by version number and taking the second
            -- answers the same at every stage, before and after authorisation.
            --
            -- Reverted attempts are skipped: one an approver sent back was never in force, so it is
            -- not a predecessor and must not displace the release that is.
            LEFT JOIN LATERAL (
                SELECT v.CreatedAt, v.CreatedBy
                FROM DocumentVersions v
                WHERE v.DocumentId = doc.Id
                  AND v.CompanyId = doc.CompanyId
                  AND COALESCE(v.IsDeleted, FALSE) = FALSE
                  AND COALESCE(v.ArchiveReason, '') <> 'Reverted'
                ORDER BY
                    CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                         THEN split_part(v.Version, '.', 1)::int ELSE -1 END DESC,
                    CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                         THEN split_part(v.Version, '.', 2)::int ELSE -1 END DESC,
                    v.Id DESC
                OFFSET 1 LIMIT 1
            ) prevver ON TRUE
            LEFT JOIN public.tblEmployee prevemp ON LTRIM(RTRIM(prevemp.empcode::text), '0') = LTRIM(RTRIM(prevver.CreatedBy::text), '0')
            {whereClause}
            ORDER BY {sortColumn} {sortDirection}
            OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            string countSql = $@"
            SELECT COUNT(1) 
            FROM Documents doc 
            {whereClause};";

            var queryParams = new
            {
                CompanyId = CompanyId,
                DocumentTypeCode = input.DocumentTypeCode,
                DivisionCode = input.DivisionCode,
                DepartmentCode = input.DepartmentCode,
                SubDepartmentCode = input.SubDepartmentCode,
                BusinessDomainCode = input.BusinessDomainCode
            };

            var items = (await _common.QueryAsync<dynamic>(dataSql, queryParams)).ToList();
            var totalCount = await _common.ExecuteScalarAsync<int>(countSql, queryParams);

            return new PaginationResult<dynamic>
            {
                Items = items,
                TotalCount = totalCount
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    //public async Task<PaginationResult<dynamic>> GetDocumentsPendingApprovalAsync(TableFiltersDto input)
    //{
    //    try
    //    {
    //        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
    //        int CompanyId = int.Parse(_CompanyId);

    //        // UC-33: Filter to show only documents in the pipeline (Not Draft, Effective, Rejected, or Obsolete)
    //        var whereClause = @"
    //            WHERE doc.CompanyId = @CompanyId 
    //              AND doc.IsDeleted = FALSE
    //              AND (
    //                  SELECT ds.Code 
    //                  FROM DocumentStateHistory dsh 
    //                  JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
    //                  WHERE dsh.DocumentId = doc.Id 
    //                  ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
    //              ) NOT IN ('DRAFT', 'EFFECTIVE', 'CLOSED', 'REJECTED', 'OBSOLETE', 'OBSOLETED', 'REVISED')";

    //        if (!string.IsNullOrWhiteSpace(input.SearchText))
    //        {
    //            var search = input.SearchText.Replace("'", "''").ToUpper();
    //            whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
    //        }

    //        string sortColumn = input.SortColumn?.ToUpper() switch
    //        {
    //            "DOCUMENTNUMBER" => "doc.DocumentNumber",
    //            "TITLE" => "doc.Title",
    //            "CREATEDAT" => "doc.CreatedAt",
    //            "CREATEDBY" => "doc.CreatedBy",
    //            "LASTMODIFIEDAT" => "doc.LastModifiedAt",
    //            "LASTMODIFIEDBY" => "doc.LastModifiedBy",
    //            _ => "doc.CreatedAt"
    //        };

    //        string sortDirection = input.SortBy?.ToUpper() == "ASC" ? "ASC" : "DESC";
    //        int offset = (input.PageNumber - 1) * input.PageSize;

    //        string dataSql = $@"
    //            SELECT DISTINCT
    //                doc.*,
    //                dv.Version,
    //                (SELECT ds.Name 
    //                 FROM DocumentStateHistory dsh 
    //                 JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
    //                 WHERE dsh.DocumentId = doc.Id 
    //                 ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1) AS CurrentStatus,
    //                -- Resolve the current workflow authority dynamically
    //                COALESCE(
    //                    (SELECT STRING_AGG(
    //                        COALESCE(LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' || COALESCE(e.lastname, ''))), r.Name, des.Name), ', '
    //                    )
    //                    FROM WorkflowExecutionSteps wes
    //                    LEFT JOIN tblEmployee e ON e.empcode = wes.AssignedUserId AND e.CompanyId = doc.CompanyId AND COALESCE(e.Active, 1) IN (1, 2)
    //                    LEFT JOIN tblsetupsdetail r ON r.sdlid = wes.AssignedRoleId
    //                    LEFT JOIN tblsetupsdetail des ON des.sdlid = wes.AssignedDesignationId
    //                    WHERE wes.WorkflowExecutionId = we.Id AND wes.IsActive = TRUE),
    //                    'Pending Training/Authorization'
    //                ) AS CurrentWorkflowAuthority,
    //                doc.CreatedAt
    //            FROM Vw_Documents doc
    //            LEFT JOIN DocumentTypes dt ON doc.DocumentTypeCode = dt.Code AND dt.CompanyId = doc.CompanyId
    //            LEFT JOIN LATERAL (
    //                SELECT Version FROM DocumentVersions 
    //                WHERE DocumentId = doc.Id AND CompanyId = doc.CompanyId AND IsActive = TRUE 
    //                ORDER BY CreatedAt DESC LIMIT 1
    //            ) dv ON TRUE
    //            LEFT JOIN WorkflowExecutions we ON we.EntityId = doc.Id AND we.CompanyId = doc.CompanyId AND we.EntityType = 'Document' AND we.Status = 'Running'
    //            {whereClause}
    //            ORDER BY {sortColumn} {sortDirection}
    //            OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

    //        string countSql = $@"
    //            SELECT COUNT(1) 
    //            FROM Documents doc 
    //            {whereClause};";

    //        var queryParams = new { CompanyId = CompanyId };

    //        var items = (await _common.QueryAsync<dynamic>(dataSql, queryParams)).ToList();
    //        var totalCount = await _common.ExecuteScalarAsync<int>(countSql, queryParams);

    //        return new PaginationResult<dynamic>
    //        {
    //            Items = items,
    //            TotalCount = totalCount
    //        };
    //    }
    //    catch (Exception ex)
    //    {
    //        throw;
    //    }
    //}

    public async Task<bool> AuthorizeDocumentPostTrainingAsync(AuthorizeDocumentDto input)
    {
        await using var transaction = await _common.BeginTransactionAsync();

        // TriggerNotificationAsync does real network I/O (a SignalR broadcast, then an SMTP
        // email send) -- calling it while still inside this transaction meant a slow/stuck
        // SMTP call kept the row lock on DocumentVersions held indefinitely. Any other request
        // touching the same document's version rows (e.g. a retry, or another approver) then
        // queued up behind it and hit Npgsql's 30s command timeout -- this is the actual cause
        // of the "Exception while reading from stream" / Npgsql.NpgsqlException 500s reported
        // against this endpoint (confirmed directly in the server log: the failing statement
        // was a trivial single-row UPDATE that should be instant, and a later retry for the
        // same document eventually succeeded only after ~204s once the blocker cleared).
        // Fix: collect what notifications are needed while still inside the transaction (cheap
        // SELECTs only), then dispatch them after the transaction has committed and released
        // its locks.
        var pendingNotifications =
            new List<(NotificationScenario Scenario, int DocumentId, string Recipient, Dictionary<string, string> Placeholders)>();
        int CompanyId;

        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            CompanyId = int.Parse(_CompanyId);
            var clientIp = _clientContextService.GetClientIP();
            //var prefix = _utilities.GetPrefix(clientIp);
            //var userId = _utilities.GetUserid(prefix);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            if (string.IsNullOrWhiteSpace(input.Action))
                throw new CustomException("An action (Approve/Reject) is required.", 400);

            // Get current state for history. Ties on ChangedAt (multiple transitions can land in the
            // same DB transaction, and NOW() is fixed per-transaction in Postgres) are broken by Id so
            // this always reflects the truly latest transition, not an arbitrary one.
            var currentState = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                SELECT dsh.ToStateId, ds.Code
                FROM DocumentStateHistory dsh
                JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                WHERE dsh.DocumentId = @DocumentId
                ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1",
                new { input.DocumentId }, transaction);

            if (currentState == null)
                throw new CustomException("Document has no recorded state.", 404);

            int fromStateId = (int)currentState.tostateid;
            string currentStateCode = (string)currentState.code;

            // An Obsoletion can never be authorized. It finishes at final approval
            // (BL-012 / CompleteObsoletionAsync) and has no content to make effective --
            // authorizing one produced a brand new EFFECTIVE document that was a copy of the
            // document being retired, which is how a retirement ended up putting the retired
            // content back into force under a new number.
            var obsoletionInfo = await _common.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT ActivityTypeCode, ParentDocumentId, CreatedBy FROM Documents WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
                new { input.DocumentId, CompanyId }, transaction);

            // An Obsoletion must never come out of this endpoint Authorized/Effective. Rather than
            // refusing the action -- which would strand any obsoletion already sitting in the
            // training/authorization queue from before this was fixed, with no way to close it --
            // the approval is honoured and lands the document where it belongs: Obsoleted.
            bool isObsoletion = string.Equals(
                (string?)obsoletionInfo?.activitytypecode, "DRT-0003", StringComparison.OrdinalIgnoreCase);

            // Only the Authorizing Authority named for this document type in Misc Policies > Authorization
            // Policy may authorize (or reject) it -- the screen already lists only their documents, but this
            // is the control: the call is refused for anyone else, or when no policy requires authorization.
            // An Obsoletion has no authorization step and is closed below as before.
            if (!isObsoletion)
            {
                bool isAuthorizingAuthority = await _common.ExecuteScalarAsync<bool>(@"
                    SELECT EXISTS (
                        SELECT 1 FROM Documents d
                        INNER JOIN DocumentTrainingAuthorizations pol
                                ON pol.CompanyId = d.CompanyId AND pol.DocumentTypeCode = d.DocumentTypeCode
                        WHERE d.Id = @DocumentId AND d.CompanyId = @CompanyId
                          AND pol.IsActive = TRUE AND pol.IsDeleted = FALSE
                          AND pol.AuthorizationRequired = TRUE
                          AND LTRIM(RTRIM(pol.AuthorizingUserId::text), '0') = LTRIM(RTRIM(@EmpCode::text), '0'));",
                    new { input.DocumentId, CompanyId, EmpCode = empCode }, transaction);

                if (!isAuthorizingAuthority)
                    throw new CustomException(
                        "You are not the authorizing authority for this document type. Authorization is set up under Misc Policies > Authorization Policy.", 403);
            }

            if (input.Action.Equals("APPROVED", StringComparison.OrdinalIgnoreCase))
            {
                if (isObsoletion)
                {
                    // No version to promote and nothing to make effective -- an Obsoletion retires a
                    // document, it does not publish one. Promoting its version here is exactly what
                    // put the retired content back into force as a live document under a new number.
                    // Deliberately before the authorization-readiness check: an obsoletion is not
                    // subject to it, and one stuck in TRAINING_PENDING must still be able to close.
                    await CompleteObsoletionAsync(
                        CompanyId,
                        input.DocumentId,
                        (int?)obsoletionInfo?.parentdocumentid,
                        (string?)obsoletionInfo?.createdby,
                        empCode,
                        transaction);

                    await transaction.CommitAsync();
                    // Same fire-and-forget dispatch the normal path uses after commit.
                    // CompleteObsoletionAsync has already raised its own notifications, so this
                    // list is normally empty here; dispatching it anyway keeps the two exits identical.
                    _ = DispatchAuthorizationNotificationsInBackground(pendingNotifications, CompanyId);
                    return true;
                }

                // Final authorization is only valid once the document is actually Authorization
                // Pending, or Approved with no training requirement (so it never went through
                // Authorization Pending to begin with). This is the same "ready" definition
                // GetPendingAuthorizationsAsync already uses for what it shows as pending authorization.
                bool trainingRequired = await _common.ExecuteScalarAsync<bool>(@"
                    SELECT EXISTS(SELECT 1 FROM DocumentTraining WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND IsActive = TRUE);",
                    new { input.DocumentId, CompanyId }, transaction);

                bool readyForFinalAuthorization = currentStateCode == "AUTHORIZATION_PENDING"
                    || (!trainingRequired && currentStateCode == "APPROVED");

                if (!readyForFinalAuthorization)
                    throw new CustomException($"Document cannot be authorized from its current state ('{currentStateCode}'). Training must be acknowledged (or not required) first.", 409);

                // Who put this version forward, and which version it is -- read BEFORE it is promoted
                // below, while it is still the pending draft (VersionType 1). The version's own
                // CreatedBy is the initiator of THIS submission: for a revision that is whoever
                // raised the revision, not the document's original author (Documents.CreatedBy).
                var pendingVersion = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                    SELECT Version, CreatedBy FROM DocumentVersions
                    WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND VersionType = 1 AND IsActive = TRUE
                    ORDER BY Id DESC LIMIT 1;",
                    new { input.DocumentId, CompanyId }, transaction);

                // The version in force before this one: when there is one, this is a Revision (a first publication has none).
                var previousEffectiveVersion = await _common.ExecuteScalarAsync<string>(@"
                    SELECT Version FROM DocumentVersions
                    WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND VersionType = 2 AND COALESCE(IsDeleted, FALSE) = FALSE
                    ORDER BY Id DESC LIMIT 1;",
                    new { input.DocumentId, CompanyId }, transaction);

                // A revision restarts the review cycle. Next Review Date was only ever set when the document was created, so a revised
                // document kept the old date and stayed "due for review" straight after it had been revised.
                if (!string.IsNullOrWhiteSpace(previousEffectiveVersion))
                {
                    var revisedTypeCode = await _common.ExecuteScalarAsync<string>(
                        "SELECT DocumentTypeCode FROM Documents WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
                        new { input.DocumentId, CompanyId }, transaction);
                    var reviewYears = await ResolveReviewYearsAsync(CompanyId, revisedTypeCode, transaction);
                    if (reviewYears != null)
                        await _common.ExecuteAsync(
                            "UPDATE Documents SET NextReviewDate = @NewDate WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
                            new { NewDate = DateTime.Today.AddYears(reviewYears.Value), input.DocumentId, CompanyId }, transaction);
                }

                // 1. Archive previous effective versions
                await _common.ExecuteAsync(@"
                    UPDATE DocumentVersions SET VersionType = 3, IsActive = FALSE, ArchiveReason = 'Revised'
                    WHERE DocumentId = @DocumentId AND VersionType = 2 AND CompanyId = @CompanyId;",
                    new { input.DocumentId, CompanyId }, transaction);

                // 2. Mark the current pending version as Effective
                await _common.ExecuteAsync(@"
                    UPDATE DocumentVersions SET VersionType = 2
                    WHERE DocumentId = @DocumentId AND VersionType = 1 AND CompanyId = @CompanyId;",
                    new { input.DocumentId, CompanyId }, transaction);

                // A revision's Document Users / Distribution List become the document's now that its version is in
                // force -- before the notifications below, which go to the people on that list.
                await ApplyStagedRevisionDistributionsAsync(CompanyId, input.DocumentId, transaction);

                // 3. Update Document State History to 'EFFECTIVE'
                await _common.ExecuteAsync(@"
                    INSERT INTO DocumentStateHistory (CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy, Comments, ChangedAt)
                    VALUES (@CompanyId, @DocumentId, @FromStateId, (SELECT Id FROM DocumentStates WHERE Code = 'EFFECTIVE'), @empCode, @Observation, NOW());",
                    new { CompanyId, input.DocumentId, fromStateId, empCode, input.Observation }, transaction);

                // The "Retrieve Physical Copies" task is NOT raised here. It used to be: it went to every person in the
                // document's user list who held any role, with an "Obsoleted Document" message, when a document merely
                // became Effective. The task belongs to the Obsoletion (see the DCA step where a document is retired).

                var docInfo = await _common.QueryFirstOrDefaultAsync<dynamic>("SELECT Title FROM Documents WHERE Id = @DocumentId", new { input.DocumentId }, transaction);

                // 5. Tell the initiator their document is authorized and effective, and confirm it
                // to the person who authorized it. Nothing sent this before: the notification
                // existed (MakeDocumentEffectiveAsync raises it) but this endpoint -- the one the
                // Authorization screen actually calls -- never went through that method, so neither
                // party was told. Queued, not sent, for the same reason as the DCA task above.
                var authorizedPlaceholders = new Dictionary<string, string>
                {
                    { "Doc Name", (string)docInfo?.title ?? "Document" },
                    { "V#", Convert.ToString((object?)pendingVersion?.version) ?? "Latest" },
                    { "Date", DateTime.Now.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture) },
                };

                // The initiator is whoever raised the Request behind this submission. The pending
                // version's CreatedBy is the APPROVER for a revision (its draft version is opened when
                // the Request is approved), which is how the initiator was missed.
                var requestInitiator = await _common.ExecuteScalarAsync<string>(@"
                    SELECT r.CreatedBy FROM DocumentRequests r
                    JOIN Documents d ON d.Id = @DocumentId AND d.CompanyId = r.CompanyId
                    WHERE r.CompanyId = @CompanyId
                      AND (r.ParentDocumentId = d.Id OR r.Id = d.RequestId)
                    ORDER BY CASE WHEN r.ParentDocumentId = d.Id THEN 0 ELSE 1 END, r.Id DESC
                    LIMIT 1;",
                    new { input.DocumentId, CompanyId }, transaction);

                var initiatorCode = (requestInitiator
                                     ?? Convert.ToString((object?)pendingVersion?.createdby)
                                     ?? (string?)obsoletionInfo?.createdby ?? "").Trim();
                var authorizerCode = (empCode ?? "").Trim();

                var recipients = new List<string>();
                foreach (var code in new[] { initiatorCode, authorizerCode })
                    AddRecipient(recipients, code);

                // A creation is told to the initiator and the authorizer only. A REVISION is told to everyone in its workflow -- the
                // approvers of the Request and of the document -- as "Document Revised", with the version it replaces.
                var effectiveScenario = NotificationScenario.DocumentAuthorizedEffective;
                if (!string.IsNullOrWhiteSpace(previousEffectiveVersion))
                {
                    effectiveScenario = NotificationScenario.DocumentRevised;
                    authorizedPlaceholders["Previous V#"] = previousEffectiveVersion.Trim();
                    foreach (var participant in await GetWorkflowParticipantsAsync(CompanyId, input.DocumentId, transaction))
                        AddRecipient(recipients, participant);
                }

                foreach (var recipient in recipients)
                {
                    pendingNotifications.Add((effectiveScenario, input.DocumentId, recipient, authorizedPlaceholders));
                }
            }
            else if (input.Action.Equals("REJECTED", StringComparison.OrdinalIgnoreCase))
            {
                // 1. Update Document State History to 'REJECTED'
                await _common.ExecuteAsync(@"
                    INSERT INTO DocumentStateHistory (CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy, Comments, ChangedAt)
                    VALUES (@CompanyId, @DocumentId, @FromStateId, (SELECT Id FROM DocumentStates WHERE Code = 'REJECTED'), @empCode, @Observation, NOW());",
                    new { CompanyId, input.DocumentId, fromStateId, empCode, input.Observation }, transaction);

                // A rejected revision never takes effect, so the list it proposed goes with it; the document keeps
                // the list of the version in force.
                await DiscardStagedRevisionDistributionsAsync(CompanyId, input.DocumentId, transaction);

                // 2. Notify the document creator about the rejection
                var docInfo = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
                    SELECT d.Title, d.CreatedBy, dv.Version 
                    FROM Documents d 
                    JOIN DocumentVersions dv ON d.Id = dv.DocumentId AND dv.IsActive = TRUE
                    WHERE d.Id = @DocumentId ORDER BY dv.CreatedAt DESC LIMIT 1",
                    new { input.DocumentId }, transaction);

                if (docInfo != null)
                {
                    // The workflow this document went through: its latest document execution. Everyone who approved it is told with the initiator(s).
                    var executionIdForNotify = await _common.ExecuteScalarAsync<int?>(@"
                        SELECT Id FROM WorkflowExecutions
                        WHERE CompanyId = @CompanyId AND EntityType = 'Document' AND EntityId = @DocumentId
                        ORDER BY Id DESC LIMIT 1;",
                        new { CompanyId, input.DocumentId }, transaction);

                    var (initiators, previousApprovers) = await GetRejectRevertRecipientsAsync(
                        CompanyId, executionIdForNotify ?? 0, "Document", input.DocumentId, empCode,
                        new[] { (string?)docInfo.createdby }, transaction);
                    pendingNotifications.AddRange(BuildRejectRevertNotifications(
                        NotificationScenario.DocumentRejected, input.DocumentId, initiators, previousApprovers,
                        (string?)docInfo.title ?? "Document", (string?)docInfo.version ?? "Latest", empCode, input.Observation ?? ""));
                }
            }
            else
            {
                throw new CustomException("Invalid action specified. Must be 'APPROVED' or 'REJECTED'.", 400);
            }

            await transaction.CommitAsync();


            //if (string.IsNullOrWhiteSpace(input.Observation))
            //    throw new Exception("Observation comment is mandatory for final authorization.");

            //// 1. Update Document Effective Date
            //// Depending on policy, you might set a future effective date here, 
            //// but for immediate enforcement, NOW() is used.
            ////await _common.ExecuteAsync(@"
            ////    UPDATE Documents 
            ////    SET 
            ////        EffectiveDate = NOW(), 
            ////        LastModifiedAt = NOW(), 
            ////        LastModifiedBy = @empCode 
            ////    WHERE Id = @DocumentId AND CompanyId = @CompanyId;",
            ////    new { input.DocumentId, CompanyId, empCode }, transaction);

            //// 2. Archive previous effective versions (e.g., VersionType 2 = Effective, 3 = Archived)
            //await _common.ExecuteAsync(@"
            //    UPDATE DocumentVersions 
            //    SET VersionType = 3, 
            //        IsActive = FALSE 
            //    WHERE DocumentId = @DocumentId 
            //      AND VersionType = 2 
            //      AND CompanyId = @CompanyId;",
            //    new { input.DocumentId, CompanyId }, transaction);

            //// 3. Mark the current pending version as Effective
            //await _common.ExecuteAsync(@"
            //    UPDATE DocumentVersions 
            //    SET VersionType = 2 
            //    WHERE DocumentId = @DocumentId 
            //      AND VersionType = 1 
            //      AND CompanyId = @CompanyId;",
            //    new { input.DocumentId, CompanyId }, transaction);

            //// 4. Update Document State History to 'EFFECTIVE'
            //await _common.ExecuteAsync(@"
            //    INSERT INTO DocumentStateHistory (CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy, Comments, ChangedAt)
            //    SELECT @CompanyId, @DocumentId, 
            //           (SELECT ToStateId FROM DocumentStateHistory WHERE DocumentId = @DocumentId ORDER BY ChangedAt DESC LIMIT 1),
            //           (SELECT Id FROM DocumentStates WHERE Code = 'EFFECTIVE'), 
            //           @empCode, @Observation, NOW();",
            //    new { CompanyId, input.DocumentId, empCode, input.Observation }, transaction);

            //// 5. Trigger DCA Notification (Physical Copy Retrieval / Obsoletion Task)
            //var dcaUsers = await _common.QueryAsync<string>(@"
            //    SELECT TRIM(e.empcode) 
            //    FROM public.tblempjobprofile ejp 
            //    INNER JOIN public.tblEmployee e ON e.empid = ejp.empid 
            //    INNER JOIN public.tblsetupsdetail sd ON sd.sdlid = ejp.roleid 
            //    WHERE sd.Name = 'DCA' 
            //      AND sd.smsid = 189 
            //      AND e.CompanyId = @CompanyId 
            //      AND COALESCE(e.Active, 1) IN (1, 2) 
            //      AND COALESCE(ejp.Active, TRUE) = TRUE", new { CompanyId }, transaction);

            //var docInfo = await _common.QueryFirstOrDefaultAsync<dynamic>("SELECT Title FROM Documents WHERE Id = @DocumentId", new { input.DocumentId }, transaction);
            //var placeholders = new Dictionary<string, string> { { "Doc Name", (string)docInfo?.title ?? "Document" }, { "V#", "Latest" } };

            //foreach (var dcaUser in dcaUsers)
            //{
            //    await _notificationComponent.TriggerNotificationAsync(NotificationScenario.PhysicalCopyRetrievalTask, CompanyId, input.DocumentId, dcaUser, placeholders, transaction);
            //}

            //await transaction.CommitAsync();

            //return true;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }

        // Fire-and-forget, deliberately NOT awaited by this method. Dispatching still includes a
        // real SMTP send -- moving it after the commit (above) stopped it blocking OTHER
        // requests via a held row lock, but this request's OWN HTTP response was still stuck
        // waiting for it to finish, which is what actually made "Approve" feel hung with no
        // feedback (confirmed: the same SMTP call measured at ~204s in production once before).
        // Runs in its own DI scope, not this request's: NotificationComponent/DMSCommon are
        // request-scoped (Program.cs) and would already be disposed by the time a plain
        // fire-and-forget continuation ran after the response is sent -- CreateScope() gets
        // fresh instances that live for exactly as long as this background dispatch needs them.
        _ = DispatchAuthorizationNotificationsInBackground(pendingNotifications, CompanyId);

        return true;
    }

    private async Task DispatchAuthorizationNotificationsInBackground(
        List<(NotificationScenario Scenario, int DocumentId, string Recipient, Dictionary<string, string> Placeholders)> notifications,
        int companyId)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var notificationComponent = scope.ServiceProvider.GetRequiredService<NotificationComponent>();

        foreach (var n in notifications)
        {
            try
            {
                await notificationComponent.TriggerNotificationAsync(n.Scenario, companyId, n.DocumentId, n.Recipient, n.Placeholders);
            }
            catch (Exception ex)
            {
                // The document action already committed successfully before this ever runs --
                // a failure here (e.g. SMTP down) must never surface as if the approval/rejection
                // itself failed, since by this point the caller already got back a success
                // response.
                _logger.LogError(ex, "AuthorizeDocumentPostTrainingAsync (background): notification dispatch failed for DocumentId={DocumentId}, Recipient={Recipient}, Scenario={Scenario}.",
                    n.DocumentId, n.Recipient, n.Scenario);
            }
        }
    }

    public async Task<PaginationResult<dynamic>> GetAuthorizedDocumentsAsync(GetAuthorizedDocumentsDto input)
    {
        try
        {
            string CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            // UC-31: Fetch historical documents where the *current user* was the one 
            // who transitioned the document to 'EFFECTIVE' or 'AUTHORIZED'
            var whereClause = @"
                WHERE doc.CompanyId = @CompanyId 
                  AND doc.IsDeleted = FALSE
                  AND EXISTS (SELECT 1 FROM DocumentStateHistory dsh 
                      JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                      WHERE dsh.DocumentId = doc.Id
                        AND ds.Code IN ('EFFECTIVE', 'AUTHORIZED')
                        AND dsh.ChangedBy = @UserId
                  )";


            if (!string.IsNullOrWhiteSpace(input.DivisionCode))
                whereClause += " AND doc.DivisionCode = @DivisionCode";
            if (!string.IsNullOrWhiteSpace(input.DepartmentCode))
                whereClause += " AND doc.DepartmentCode = @DepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.SubDepartmentCode))
                whereClause += " AND doc.SubDepartmentCode = @SubDepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.BusinessDomainCode))
                whereClause += " AND doc.BusinessDomainCode = @BusinessDomainCode";
            if (!string.IsNullOrWhiteSpace(input.DocumentTypeCode))
                whereClause += " AND doc.DocumentTypeCode = @DocumentTypeCode";


            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
            }

            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "DOCUMENTNUMBER" => "doc.DocumentNumber",
                "TITLE" => "doc.Title",
                "DATEOFAUTHORIZATION" => "doc.DateOfAuthorization",
                "VERSION" => "dv.Version",
                "CREATEDAT" => "doc.CreatedAt",
                "CREATEDBY" => "doc.CreatedBy",
                "LASTMODIFIEDAT" => "doc.LastModifiedAt",
                "LASTMODIFIEDBY" => "doc.LastModifiedBy",
                _ => "DateOfAuthorization"
            };

            string sortDirection = input.SortBy?.ToUpper() == "ASC" ? "ASC" : "DESC";
            int offset = (input.PageNumber - 1) * input.PageSize;

            string dataSql = $@"
                SELECT 
                    doc.Id AS DocumentId,
                    doc.DocumentNumber,
                    doc.Title,
                    dt.Name AS DocumentType,
                    dt.Code AS DocumentTypeCode,
                    dv.Version,
                    doc.EffectiveDate,
                    (SELECT dsh2.ChangedAt 
                     FROM DocumentStateHistory dsh2 
                     JOIN DocumentStates ds2 ON ds2.Id = dsh2.ToStateId
                     WHERE dsh2.DocumentId = doc.Id 
                       AND ds2.Code IN ('EFFECTIVE', 'AUTHORIZED') 
                       AND dsh2.ChangedBy = @UserId 
                     ORDER BY dsh2.ChangedAt DESC, dsh2.Id DESC LIMIT 1) AS DateOfAuthorization
                FROM Documents doc
                LEFT JOIN DocumentTypes dt ON doc.DocumentTypeCode = dt.Code
                LEFT JOIN DocumentVersions dv ON dv.DocumentId = doc.Id AND dv.IsActive = TRUE
                {whereClause}
                ORDER BY {sortColumn} {sortDirection}
                OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            string countSql = $@"
                SELECT COUNT(1) 
                FROM Documents doc 
                {whereClause};";

            var queryParams = new
            {
                CompanyId = CompanyId,
                UserId = empCode,
                DivisionCode = input.DivisionCode,
                DepartmentCode = input.DepartmentCode,
                SubDepartmentCode = input.SubDepartmentCode,
                BusinessDomainCode = input.BusinessDomainCode,
                DocumentTypeCode = input.DocumentTypeCode
            };

            var items = (await _common.QueryAsync<dynamic>(dataSql, queryParams)).ToList();
            var totalCount = await _common.ExecuteScalarAsync<int>(countSql, queryParams);

            return new PaginationResult<dynamic>
            {
                Items = items,
                TotalCount = totalCount
            };
        }
        catch (Exception)
        {
            throw;
        }
    }

    public async Task<PaginationResult<dynamic>> GetDocumentsPendingTrainingAcknowledgmentAsync(GetDocumentsPendingTrainingDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            var whereClause = @"
                WHERE doc.CompanyId = @CompanyId
                  AND doc.IsDeleted = FALSE
                  AND dut.TrainingMode = @TrainingMode
                  AND (tr.ReadyForAuthorization IS NULL OR tr.ReadyForAuthorization = FALSE)
                  AND (
                      SELECT ds.Code
                      FROM DocumentStateHistory dsh
                      JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                      WHERE dsh.DocumentId = doc.Id
                      ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                  ) = 'TRAINING_PENDING'
                  -- An Obsoletion retires a document; it has no content to train anyone on and
                  -- nothing to authorize (FSD 4.1.3 assigns it no users, and neither Process Map
                  -- has a training or authorization step after QA approval). It must never be
                  -- listed here.
                  AND COALESCE((SELECT d2.ActivityTypeCode FROM Documents d2 WHERE d2.Id = doc.Id), '') <> 'DRT-0003'";

            //if (!string.IsNullOrWhiteSpace(input.DocumentCategoryFilter))
            //{
            //    if (input.DocumentCategoryFilter.ToUpper() == "SOP")
            //    {
            //        whereClause += " AND UPPER(dt.Code) = 'SOP'";
            //    }
            //    else if (input.DocumentCategoryFilter.ToUpper() == "OTHER" || input.DocumentCategoryFilter.ToUpper() == "OTHER DOCUMENT")
            //    {
            //        whereClause += " AND UPPER(dt.Code) != 'SOP'";
            //    }
            //}

            if (!string.IsNullOrWhiteSpace(input.DivisionCode))
                whereClause += " AND doc.DivisionCode = @DivisionCode";
            if (!string.IsNullOrWhiteSpace(input.DepartmentCode))
                whereClause += " AND doc.DepartmentCode = @DepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.SubDepartmentCode))
                whereClause += " AND doc.SubDepartmentCode = @SubDepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.BusinessDomainCode))
                whereClause += " AND doc.BusinessDomainCode = @BusinessDomainCode";
            if (!string.IsNullOrWhiteSpace(input.DocumentTypeCode))
                whereClause += " AND doc.DocumentTypeCode = @DocumentTypeCode";

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
            }

            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "DOCUMENTNUMBER" => "doc.DocumentNumber",
                "TITLE" => "doc.Title",
                "CREATEDAT" => "doc.CreatedAt",
                "CREATEDBY" => "doc.CreatedBy",
                "LASTMODIFIEDAT" => "doc.LastModifiedAt",
                "LASTMODIFIEDBY" => "doc.LastModifiedBy",
                _ => "doc.CreatedAt"
            };

            string sortDirection = input.SortBy?.ToUpper() == "ASC" ? "ASC" : "DESC";
            int offset = (input.PageNumber - 1) * input.PageSize;

            string dataSql = $@"
                SELECT DISTINCT
                    doc.*, 
                    dv.Version,
                    dut.TrainingMode AS TrainingMode,
                    tr.TrainingProofURL,
                    doc.CreatedAt,
                    (SELECT COUNT(1) FROM DocumentUserTraining dut2 WHERE dut2.DocumentId = doc.Id AND dut2.TrainingMode = @TrainingMode AND dut2.IsDeleted = FALSE) AS TotalAssigned,
                    (SELECT COUNT(1) FROM DocumentUserTraining dut2 WHERE dut2.DocumentId = doc.Id AND dut2.TrainingMode = @TrainingMode AND dut2.TrainingStatus = 1 AND dut2.IsDeleted = FALSE) AS TotalCompleted,
                    (SELECT COALESCE(AVG(AssessmentScore), 0) FROM DocumentUserTraining dut2 WHERE dut2.DocumentId = doc.Id AND dut2.TrainingMode = @TrainingMode AND dut2.TrainingStatus = 1 AND dut2.IsDeleted = FALSE) AS AverageScore,
                    prevver.CreatedAt AS PreviousVersionCreatedOn,
                    COALESCE(
                        NULLIF(LTRIM(RTRIM(COALESCE(prevemp.firstname, '') || ' ' || COALESCE(prevemp.midname, '') || ' ' || COALESCE(prevemp.lastname, ''))), ''),
                        prevver.CreatedBy
                    )::character varying AS PreviousVersionCreatedBy
                FROM Vw_Documents doc
                -- VersionType = 1 (pending), not just IsActive -- while a document sits in
                -- TRAINING_PENDING, the version it's actually being trained on (1) and the
                -- still-Effective one it will replace (2) are BOTH active simultaneously (the old
                -- one isn't archived until final authorization promotes the new one). Joining on
                -- IsActive alone matched both, fanning this document out into two rows -- one per
                -- version -- which is why it showed twice (1.0 and 2.1) on this screen.
                LEFT JOIN DocumentVersions dv ON dv.DocumentId = doc.Id AND dv.IsActive = TRUE AND dv.VersionType = 1
                INNER JOIN DocumentTraining tr ON tr.DocumentId = doc.Id AND tr.IsActive = TRUE
                LEFT JOIN DocumentUserTraining dut ON dut.DocumentId = doc.Id
                -- Raw document row, needed for ParentDocumentId (Vw_Documents may not expose it)
                LEFT JOIN Documents rawdoc ON rawdoc.Id = doc.Id AND rawdoc.CompanyId = doc.CompanyId
                -- The version before this one -- what this record supersedes.
                --
                -- Not merely the archived one: a version is only archived once its successor is authorised,
                -- so while a revision is out for approval nothing is archived yet and the approver
                -- deciding on it would see nothing. Ordering by version number and taking the second
                -- answers the same at every stage, before and after authorisation.
                --
                -- Reverted attempts are skipped: one an approver sent back was never in force, so it is
                -- not a predecessor and must not displace the release that is.
                LEFT JOIN LATERAL (
                    SELECT v.CreatedAt, v.CreatedBy
                    FROM DocumentVersions v
                    WHERE v.DocumentId = doc.Id
                      AND v.CompanyId = doc.CompanyId
                      AND COALESCE(v.IsDeleted, FALSE) = FALSE
                      AND COALESCE(v.ArchiveReason, '') <> 'Reverted'
                    ORDER BY
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 1)::int ELSE -1 END DESC,
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 2)::int ELSE -1 END DESC,
                        v.Id DESC
                    OFFSET 1 LIMIT 1
                ) prevver ON TRUE
                LEFT JOIN public.tblEmployee prevemp ON LTRIM(RTRIM(prevemp.empcode::text), '0') = LTRIM(RTRIM(prevver.CreatedBy::text), '0')
                {whereClause}
                ORDER BY {sortColumn} {sortDirection}
                OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            string countSql = $@"
                SELECT COUNT(DISTINCT doc.Id) 
                FROM Documents doc 
                LEFT JOIN DocumentTypes dt ON doc.DocumentTypeCode = dt.Code
                INNER JOIN DocumentTraining tr ON tr.DocumentId = doc.Id AND tr.IsActive = TRUE 
                LEFT JOIN DocumentUserTraining dut ON dut.DocumentId = doc.Id
                {whereClause};";

            var queryParams = new
            {
                CompanyId = CompanyId,
                UserId = empCode,
                DivisionCode = input.DivisionCode,
                DepartmentCode = input.DepartmentCode,
                SubDepartmentCode = input.SubDepartmentCode,
                BusinessDomainCode = input.BusinessDomainCode,
                DocumentTypeCode = input.DocumentTypeCode,
                TrainingMode = input.Requeststatus == "Classroom" ? 1 : 2
            };

            var items = (await _common.QueryAsync<dynamic>(dataSql, queryParams)).ToList();
            var totalCount = await _common.ExecuteScalarAsync<int>(countSql, queryParams);

            return new PaginationResult<dynamic>
            {
                Items = items,
                TotalCount = totalCount
            };
        }
        catch (Exception)
        {
            throw;
        }
    }

    /// <summary>
    /// Lightweight companion to GetDocumentsPendingTrainingAcknowledgmentAsync (same "list" +
    /// "list-counts" pattern as GetPendingAuthorizationsAsync / GetPendingAuthorizationCountsAsync)
    /// for badge counts (e.g. the sidebar's Training for SOP Documents entry) that only need a
    /// number, not the full paginated dataset with its per-document training-progress joins.
    /// Unlike the list endpoint, this ignores Requeststatus/TrainingMode and counts documents
    /// pending training across both Classroom and Online — a document is deduplicated (counted
    /// once) even if it has assignees in both modes.
    /// </summary>
    public async Task<int> GetDocumentsPendingTrainingCountAsync(GetDocumentsPendingTrainingDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            int CompanyId = int.Parse(_CompanyId);

            var whereClause = @"
                WHERE doc.CompanyId = @CompanyId
                  AND doc.IsDeleted = FALSE
                  AND dut.TrainingMode = @TrainingMode
                  AND (tr.ReadyForAuthorization IS NULL OR tr.ReadyForAuthorization = FALSE)
                  AND (
                      SELECT ds.Code
                      FROM DocumentStateHistory dsh
                      JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                      WHERE dsh.DocumentId = doc.Id
                      ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                  ) = 'TRAINING_PENDING'";

            if (!string.IsNullOrWhiteSpace(input.DivisionCode))
                whereClause += " AND doc.DivisionCode = @DivisionCode";
            if (!string.IsNullOrWhiteSpace(input.DepartmentCode))
                whereClause += " AND doc.DepartmentCode = @DepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.SubDepartmentCode))
                whereClause += " AND doc.SubDepartmentCode = @SubDepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.BusinessDomainCode))
                whereClause += " AND doc.BusinessDomainCode = @BusinessDomainCode";
            if (!string.IsNullOrWhiteSpace(input.DocumentTypeCode))
                whereClause += " AND doc.DocumentTypeCode = @DocumentTypeCode";

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
            }

            string countSql = $@"
                SELECT COUNT(DISTINCT doc.Id)
                FROM Vw_Documents doc
                INNER JOIN DocumentTraining tr ON tr.DocumentId = doc.Id AND tr.IsActive = TRUE
                LEFT JOIN DocumentUserTraining dut ON dut.DocumentId = doc.Id
                {whereClause};";

            var queryParams = new
            {
                CompanyId = CompanyId,
                DivisionCode = input.DivisionCode,
                DepartmentCode = input.DepartmentCode,
                SubDepartmentCode = input.SubDepartmentCode,
                BusinessDomainCode = input.BusinessDomainCode,
                DocumentTypeCode = input.DocumentTypeCode,
                TrainingMode = input.Requeststatus == "Classroom" ? 1 : 2
            };

            return await _common.ExecuteScalarAsync<int>(countSql, queryParams);
        }
        catch (Exception)
        {
            throw;
        }
    }

    // Same scope/filters as GetDocumentsPendingTrainingCountAsync, but returns both tabs'
    // counts (plus their total) in one query instead of requiring one call per TrainingMode --
    // for populating both tab badges on the SOP Document Training screen from a single request.
    public async Task<DocumentsPendingTrainingCountsDto> GetDocumentsPendingTrainingCountsAsync(GetDocumentsPendingTrainingDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            int CompanyId = int.Parse(_CompanyId);

            var whereClause = @"
                WHERE doc.CompanyId = @CompanyId
                  AND doc.IsDeleted = FALSE
                  AND (tr.ReadyForAuthorization IS NULL OR tr.ReadyForAuthorization = FALSE)
                  AND (
                      SELECT ds.Code
                      FROM DocumentStateHistory dsh
                      JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                      WHERE dsh.DocumentId = doc.Id
                      ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                  ) = 'TRAINING_PENDING'";

            if (!string.IsNullOrWhiteSpace(input.DivisionCode))
                whereClause += " AND doc.DivisionCode = @DivisionCode";
            if (!string.IsNullOrWhiteSpace(input.DepartmentCode))
                whereClause += " AND doc.DepartmentCode = @DepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.SubDepartmentCode))
                whereClause += " AND doc.SubDepartmentCode = @SubDepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.BusinessDomainCode))
                whereClause += " AND doc.BusinessDomainCode = @BusinessDomainCode";
            if (!string.IsNullOrWhiteSpace(input.DocumentTypeCode))
                whereClause += " AND doc.DocumentTypeCode = @DocumentTypeCode";

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
            }

            string countSql = $@"
                SELECT
                    COUNT(DISTINCT doc.Id) FILTER (WHERE dut.TrainingMode = 1) AS ClassroomCount,
                    COUNT(DISTINCT doc.Id) FILTER (WHERE dut.TrainingMode = 2) AS OnlineCount,
                    COUNT(DISTINCT doc.Id) AS TotalCount
                FROM Vw_Documents doc
                INNER JOIN DocumentTraining tr ON tr.DocumentId = doc.Id AND tr.IsActive = TRUE
                LEFT JOIN DocumentUserTraining dut ON dut.DocumentId = doc.Id
                {whereClause};";

            var queryParams = new
            {
                CompanyId = CompanyId,
                DivisionCode = input.DivisionCode,
                DepartmentCode = input.DepartmentCode,
                SubDepartmentCode = input.SubDepartmentCode,
                BusinessDomainCode = input.BusinessDomainCode,
                DocumentTypeCode = input.DocumentTypeCode
            };

            var result = await _common.QuerySingleAsync<DocumentsPendingTrainingCountsDto>(countSql, queryParams);
            return result ?? new DocumentsPendingTrainingCountsDto();
        }
        catch (Exception)
        {
            throw;
        }
    }

    public async Task<PaginationResult<dynamic>> GetApprovedEffectiveDocumentsAsync(GetApprovedDocumentsFilterDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            int CompanyId = int.Parse(_CompanyId);

            // Base condition: Document is not deleted, and either:
            //  - its current state is 'EFFECTIVE', or
            //  - it is mid-Revision (REVISED, then APPROVED/TRAINING_PENDING/AUTHORIZATION_PENDING
            //    on its OWN resubmission's approval -- the same transitional states a brand-new
            //    document also passes through) AND it has been EFFECTIVE at least once before.
            // REVISED alone was the original fix: TransitionParentDocumentStateAsync sets it the
            // moment a Revision Request is approved, well before the user has even resubmitted a
            // new draft (reported live: SOP-004/015/027/040/051 all currently REVISED and invisible
            // here). But once that resubmission is itself approved, SubmitDocumentAsync/
            // HandlePostApprovalAsync move the document on to APPROVED -> TRAINING_PENDING ->
            // AUTHORIZATION_PENDING -- the identical codes a first-time submission sits in -- so
            // REVISED-only dropped the document right back out the moment anyone approved it.
            // Reported live: IT-II-SOP-001, mid-revision and in TRAINING_PENDING, showed "No
            // records to show" here even though its old v1.0 is still the controlled, in-force
            // copy and still ought to be visible as the thing a reader would call "approved" right
            // now. The "ever been EFFECTIVE" check is what keeps a brand-new document (also
            // sitting in APPROVED/TRAINING_PENDING/AUTHORIZATION_PENDING, but never yet issued)
            // correctly excluded -- it has nothing approved to show yet.
            var whereClause = @"
                WHERE doc.CompanyId = @CompanyId
                  AND doc.IsDeleted = FALSE
                  AND (
                      (
                          SELECT ds.Code
                          FROM DocumentStateHistory dsh
                          JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                          WHERE dsh.DocumentId = doc.Id
                          ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                      ) = 'EFFECTIVE'
                      OR (
                          (
                              SELECT ds.Code
                              FROM DocumentStateHistory dsh
                              JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                              WHERE dsh.DocumentId = doc.Id
                              ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                          ) IN ('REVISED', 'APPROVED', 'TRAINING_PENDING', 'AUTHORIZATION_PENDING')
                          AND EXISTS (
                              SELECT 1
                              FROM DocumentStateHistory dsh2
                              JOIN DocumentStates ds2 ON ds2.Id = dsh2.ToStateId
                              WHERE dsh2.DocumentId = doc.Id AND ds2.Code = 'EFFECTIVE'
                          )
                      )
                      -- A Revision runs on this same document (OpenRevisionDraftVersionAsync), so while
                      -- it is out for approval, rejected, or sent back for rework its latest state is
                      -- PENDING_APPROVAL / REJECTED / DRAFT -- none of which matched above, and the
                      -- document vanished from this report mid-revision. Its previous effective version
                      -- stays in force until MakeDocumentEffectiveAsync swaps it, so it stays listed:
                      -- anything that has been EFFECTIVE and still has an active effective version,
                      -- until it is actually obsoleted.
                      OR (
                          (
                              SELECT ds.Code
                              FROM DocumentStateHistory dsh
                              JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                              WHERE dsh.DocumentId = doc.Id
                              ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                          ) NOT IN ('OBSOLETE', 'OBSOLETED')
                          AND EXISTS (
                              SELECT 1
                              FROM DocumentStateHistory dsh3
                              JOIN DocumentStates ds3 ON ds3.Id = dsh3.ToStateId
                              WHERE dsh3.DocumentId = doc.Id AND ds3.Code = 'EFFECTIVE'
                          )
                          AND EXISTS (
                              SELECT 1 FROM DocumentVersions dvEff
                              WHERE dvEff.DocumentId = doc.Id AND dvEff.CompanyId = doc.CompanyId
                                AND dvEff.VersionType = 2 AND dvEff.IsActive = TRUE
                          )
                      )
                  )";

            if (!string.IsNullOrWhiteSpace(input.DivisionCode))
                whereClause += " AND doc.DivisionCode = @DivisionCode";
            if (!string.IsNullOrWhiteSpace(input.DepartmentCode))
                whereClause += " AND doc.DepartmentCode = @DepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.SubDepartmentCode))
                whereClause += " AND doc.SubDepartmentCode = @SubDepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.BusinessDomainCode))
                whereClause += " AND doc.BusinessDomainCode = @BusinessDomainCode";
            if (!string.IsNullOrWhiteSpace(input.DocumentTypeCode))
                whereClause += " AND doc.DocumentTypeCode = @DocumentTypeCode";

            // Upload Old Documents -> "Uploaded Documents": only documents that came in by legacy
            // upload or bulk import. Those carry a marker row in DocumentStateHistory (written with
            // no FromStateId and a 'Legacy upload' / 'Bulk imported' comment); documents imported
            // before the marker existed have no history at all. Anything authored in the system has
            // neither, so it stays out -- this tab used to list those too, which is what the client
            // wanted segregated. A legacy document later revised keeps its marker, so it stays listed.
            if (input.ImportedOnly)
            {
                whereClause += @"
                  AND (
                      EXISTS (
                          SELECT 1 FROM DocumentStateHistory dshImp
                          WHERE dshImp.DocumentId = doc.Id AND dshImp.CompanyId = doc.CompanyId
                            AND dshImp.FromStateId IS NULL
                            AND (dshImp.Comments LIKE 'Legacy upload%' OR dshImp.Comments LIKE 'Bulk imported%')
                      )
                      OR NOT EXISTS (
                          SELECT 1 FROM DocumentStateHistory dshAny
                          WHERE dshAny.DocumentId = doc.Id AND dshAny.CompanyId = doc.CompanyId
                      )
                  )";
            }

            // 1. Keyword Search
            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@" AND (UPPER(doc.Title) LIKE '%{search}%' OR UPPER(doc.DocumentNumber) LIKE '%{search}%')";
            }

            // 2. Date Range Filters
            if (!string.IsNullOrWhiteSpace(input.ApprovedFromDate) && !string.IsNullOrWhiteSpace(input.ApprovedToDate))
            {
                whereClause += @" AND EXISTS (
                        SELECT 1 FROM DocumentStateHistory dshDate 
                        JOIN DocumentStates dsDate ON dsDate.Id = dshDate.ToStateId
                        WHERE dshDate.DocumentId = doc.Id 
                          AND dsDate.Code = 'EFFECTIVE'
                          AND dshDate.ChangedAt::date >= @ApprovedFromDate::date AND dshDate.ChangedAt::date <= @ApprovedToDate::date
                    )";
            }

            if (!string.IsNullOrWhiteSpace(input.RequestCreatedFromDate) && !string.IsNullOrWhiteSpace(input.RequestCreatedToDate))
            {
                whereClause += " AND (doc.CreatedAt::date >= @RequestCreatedFromDate::date AND doc.CreatedAt::date <= @RequestCreatedToDate::date)";
            }
            if (!string.IsNullOrWhiteSpace(input.RequestCreatedBy) && !string.IsNullOrWhiteSpace(input.RequestCreatedBy))
            {
                whereClause += " AND doc.CreatedBy = @RequestCreatedBy";
            }

            if (input.DateFrom.HasValue && input.DateTo.HasValue)
            {
                if (!string.IsNullOrWhiteSpace(input.DateFilterType) && input.DateFilterType.Equals("CreationDate", StringComparison.OrdinalIgnoreCase))
                {
                    whereClause += " AND (doc.CreatedAt::date >= @DateFrom::date AND doc.CreatedAt::date <= @DateTo::date)";
                }
                else
                {
                    // Default to Approval/Authorization Date filter
                    whereClause += @" AND EXISTS (
                        SELECT 1 FROM DocumentStateHistory dshDate 
                        JOIN DocumentStates dsDate ON dsDate.Id = dshDate.ToStateId
                        WHERE dshDate.DocumentId = doc.Id 
                          AND dsDate.Code = 'EFFECTIVE'
                          AND dshDate.ChangedAt::date >= @DateFrom::date AND dshDate.ChangedAt::date <= @DateTo::date
                    )";
                }
            }

            // 3. Sorting
            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "DOCUMENTNUMBER" => "doc.DocumentNumber",
                "TITLE" => "doc.Title",
                "DATEOFAUTHORIZATION" => "doc.DateOfAuthorization",
                "VERSION" => "dv.Version",
                "CREATEDAT" => "doc.CreatedAt",
                "CREATEDBY" => "doc.CreatedBy",
                "LASTMODIFIEDAT" => "doc.LastModifiedAt",
                "LASTMODIFIEDBY" => "doc.LastModifiedBy",
                _ => "DateOfAuthorization"
            };

            string sortDirection = input.SortBy?.ToUpper() == "ASC" ? "ASC" : "DESC";
            int offset = (input.PageNumber - 1) * input.PageSize;

            // 4. Data Query
            string dataSql = $@"
                SELECT
                    Distinct doc.*,
                    (SELECT dsh2.ChangedAt
                     FROM DocumentStateHistory dsh2
                     JOIN DocumentStates ds2 ON ds2.Id = dsh2.ToStateId
                     WHERE dsh2.DocumentId = doc.Id
                       AND ds2.Code = 'EFFECTIVE'
                     ORDER BY dsh2.ChangedAt DESC, dsh2.Id DESC LIMIT 1) AS DateOfAuthorization,
                    prevver.CreatedAt AS PreviousVersionCreatedOn,
                    COALESCE(
                        NULLIF(LTRIM(RTRIM(COALESCE(prevemp.firstname, '') || ' ' || COALESCE(prevemp.midname, '') || ' ' || COALESCE(prevemp.lastname, ''))), ''),
                        prevver.CreatedBy
                    )::character varying AS PreviousVersionCreatedBy
                FROM VW_Documents doc
                LEFT JOIN DocumentTypes dt ON doc.DocumentTypeCode = dt.Code AND dt.CompanyId = doc.CompanyId
                LEFT JOIN DocumentVersions dv ON dv.DocumentId = doc.Id AND dv.VersionType = 2 AND dv.IsActive = TRUE
                -- Raw document row, needed for ParentDocumentId (VW_Documents may not expose it)
                LEFT JOIN Documents rawdoc ON rawdoc.Id = doc.Id AND rawdoc.CompanyId = doc.CompanyId
                -- The version before this one -- what this record supersedes.
                --
                -- Not merely the archived one: a version is only archived once its successor is authorised,
                -- so while a revision is out for approval nothing is archived yet and the approver
                -- deciding on it would see nothing. Ordering by version number and taking the second
                -- answers the same at every stage, before and after authorisation.
                --
                -- Reverted attempts are skipped: one an approver sent back was never in force, so it is
                -- not a predecessor and must not displace the release that is.
                LEFT JOIN LATERAL (
                    SELECT v.CreatedAt, v.CreatedBy
                    FROM DocumentVersions v
                    WHERE v.DocumentId = doc.Id
                      AND v.CompanyId = doc.CompanyId
                      AND COALESCE(v.IsDeleted, FALSE) = FALSE
                      AND COALESCE(v.ArchiveReason, '') <> 'Reverted'
                    ORDER BY
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 1)::int ELSE -1 END DESC,
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 2)::int ELSE -1 END DESC,
                        v.Id DESC
                    OFFSET 1 LIMIT 1
                ) prevver ON TRUE
                LEFT JOIN public.tblEmployee prevemp ON LTRIM(RTRIM(prevemp.empcode::text), '0') = LTRIM(RTRIM(prevver.CreatedBy::text), '0')
                {whereClause}
                ORDER BY {sortColumn} {sortDirection}
                OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            string countSql = $@"
                SELECT COUNT(Distinct doc.Id) 
                FROM VW_Documents doc 
                {whereClause};";

            var queryParams = new
            {
                CompanyId = CompanyId,
                DateFrom = input.DateFrom,
                DateTo = input.DateTo,
                ApprovedFromDate = input.ApprovedFromDate,
                ApprovedToDate = input.ApprovedToDate,
                RequestCreatedFromDate = input.RequestCreatedFromDate,
                RequestCreatedToDate = input.RequestCreatedToDate,
                DivisionCode = input.DivisionCode,
                DepartmentCode = input.DepartmentCode,
                SubDepartmentCode = input.SubDepartmentCode,
                BusinessDomainCode = input.BusinessDomainCode,
                DocumentTypeCode = input.DocumentTypeCode,
                RequestCreatedBy = input.RequestCreatedBy
            };

            var documents = (await _common.QueryAsync<dynamic>(dataSql, queryParams)).ToList();
            var totalCount = await _common.ExecuteScalarAsync<int>(countSql, queryParams);

            if (!documents.Any())
            {
                return new PaginationResult<dynamic> { Items = new List<dynamic>(), TotalCount = 0 };
            }

            // 5. Fetch Distribution Lists for the retrieved documents
            var documentIds = documents.Select(x => (int)x.id).ToArray();

            // LEFT JOINs to TblEmpJobProfile/tblEmployee resolve each role-distribution row to the
            // employee(s) actually holding that role -- a role held by several people fans out
            // into one row per employee here, and a role nobody currently holds still shows once
            // with blank employee columns (LEFT, not INNER, so a role rule is never silently
            // dropped just because it's unstaffed). This is a display-only resolution for this
            // report; it doesn't touch DocumentUserDistributions or how that table gets populated.
            var roleDistributions = (await _common.QueryAsync<dynamic>(@"
                -- A Division / Department left blank on the row means all of them; the cell says so rather than staying empty.
                SELECT drd.DocumentId, r.sdlid AS RoleId, r.Name AS RoleName,
                       CASE WHEN COALESCE(drd.DivisionCode, '') = '' THEN 'All' ELSE div.Name END AS Division,
                       CASE WHEN COALESCE(drd.DepartmentCode, '') = '' THEN 'All' ELSE dep.Name END AS Department,
                       e.empCode AS EmployeeCode,
                       LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' || COALESCE(e.lastname, ''))) AS EmployeeName
                FROM DocumentRoleDistributions drd
                LEFT JOIN tblsetupsdetail r ON drd.RoleId = r.sdlid
                LEFT JOIN tblsetupsdetail div ON div.sdlid::text = drd.DivisionCode AND div.smsid = 70
                LEFT JOIN tblsetupsdetail dep ON dep.sdlid::text = drd.DepartmentCode AND dep.smsid = 84
                -- Only the holders inside the organisation unit the row names (blank level = all), the same rule the
                -- document's user list is built with; matching on the role alone listed its holders in every other
                -- department too.
                LEFT JOIN (TblEmpJobProfile ejp
                           INNER JOIN tblEmployee e ON e.empid = ejp.empid AND e.CompanyId = ejp.CompanyId AND COALESCE(e.Active, 1) IN (1, 2))
                       ON ejp.roleid = drd.RoleId AND COALESCE(ejp.Active, TRUE) = TRUE AND ejp.CompanyId = drd.CompanyId
                      AND (COALESCE(drd.DivisionCode, '') = '' OR drd.DivisionCode = e.divid::text)
                      AND (COALESCE(drd.DepartmentCode, '') = '' OR drd.DepartmentCode = e.mdptid::text)
                      AND (COALESCE(drd.SubDepartmentCode, '') = '' OR drd.SubDepartmentCode = e.dptid::text)
                WHERE drd.CompanyId = @CompanyId AND drd.DocumentId = ANY(@DocumentIds);",
                new { CompanyId, DocumentIds = documentIds })).ToList();

            var userDistributions = (await _common.QueryAsync<dynamic>(@"
                SELECT dud.DocumentId, e.empCode AS EmployeeCode, 
                       LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' || COALESCE(e.lastname, ''))) AS EmployeeName
                FROM DocumentUserDistributions dud
                LEFT JOIN tblEmployee e on LPAD(dud.EmployeeCode::text, 9, '0') = e.empCode  AND e.CompanyId = @CompanyId
                WHERE dud.CompanyId = @CompanyId AND dud.DocumentId = ANY(@DocumentIds);",
                new { CompanyId, DocumentIds = documentIds })).ToList();

            // 6. Map Distributions back to their respective documents
            var finalResult = documents.Select(doc =>
            {
                var docDict = (IDictionary<string, object>)doc;
                int currentDocId = (int)docDict["id"];

                docDict["RoleDistributions"] = roleDistributions.Where(r => (int)r.documentid == currentDocId).ToList();
                docDict["UserDistributions"] = userDistributions.Where(u => (int)u.documentid == currentDocId).ToList();

                return docDict;
            }).ToList<dynamic>();

            return new PaginationResult<dynamic>
            {
                Items = finalResult,
                TotalCount = totalCount
            };
        }
        catch (Exception)
        {
            throw;
        }
    }

    private class ParsedRow
    {
        public int RowNumber { get; set; }
        public string[] Columns { get; set; } = Array.Empty<string>();
    }

    // Every cell of the import file goes through this as it is read, before anything is parsed,
    // looked up or compared -- Excel and CSV alike. string.Trim() alone is not enough for pasted
    // spreadsheet data: it leaves a byte-order mark and zero-width spaces (invisible, and not
    // "whitespace" to .NET) on the ends of a value, so "Information Technology" and
    // "Information Technology<U+200B>" looked identical on screen but failed the Division lookup.
    // Whitespace here includes tabs, line breaks and non-breaking spaces.
    private static string NormalizeCell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";

        static bool IsTrimmable(char c) =>
            char.IsWhiteSpace(c) || c is '﻿' or '​' or '‌' or '‍' or '⁠';

        int start = 0, end = value.Length;
        while (start < end && IsTrimmable(value[start])) start++;
        while (end > start && IsTrimmable(value[end - 1])) end--;
        return value.Substring(start, end - start);
    }

    /// <summary>
    /// The version of a document brought in as already in force (Active Archival upload, Bulk Import). A person types it, so a whole number
    /// ("4", "3", "1") used to be stored as it was and showed up next to the system's own "1.0", "1.1" ... Whole numbers get ".0"; blank is
    /// "1.0"; anything else (already "2.1", or a format of the company's own) is kept as typed.
    /// </summary>
    private static string NormalizeLegacyVersion(string? version)
    {
        var v = (version ?? string.Empty).Trim();
        if (v.Length == 0) return "1.0";
        return System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+$") ? v + ".0" : v;
    }

    public async Task<List<string>> BulkImportDocumentMetadataAsync(IFormFile excelFile)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int CompanyId = int.Parse(_CompanyId);
        var clientIp = _clientContextService.GetClientIP();
        var empId = _utilities.GetEmpid(clientIp);
        var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());
        // A record must never be saved without knowing who made it. A blank code means the employee lookup
        // failed (the remote HCMS database was slow), not that nobody is logged in -- refuse, instead of
        // saving a blank CreatedBy that later shows as an empty "Requested By" and duplicates inbox rows.
        if (string.IsNullOrWhiteSpace(empCode))
            throw new CustomException("Your session could not be verified. Please try again.", 401);

        //LogToFile($"[BULK IMPORT] Starting import. ClientIP: {clientIp}, EmpId: {empId}, EmpCode: {empCode}, CompanyId: {CompanyId}");

        var results = new List<string>();
        if (excelFile == null || excelFile.Length == 0)
        {
            //LogToFile("[BULK IMPORT] Error: No file provided or file length is 0.");
            results.Add("Error: No file provided.");
            return results;
        }

        var parsedRows = new List<ParsedRow>();
        var fileExtension = Path.GetExtension(excelFile.FileName).ToLower();
        //LogToFile($"[BULK IMPORT] File name: '{excelFile.FileName}', extension: '{fileExtension}', length: {excelFile.Length} bytes.");

        if (fileExtension == ".xlsx" || fileExtension == ".xls")
        {
            try
            {
                //LogToFile("[BULK IMPORT] Opening file as Excel package...");
                using var stream = excelFile.OpenReadStream();
                using var package = new ExcelPackage(stream);
                var worksheet = package.Workbook.Worksheets.FirstOrDefault();
                if (worksheet == null || worksheet.Dimension == null)
                {
                    //LogToFile("[BULK IMPORT] Error: Excel worksheet or dimension is null.");
                    results.Add("Error: Excel worksheet is empty or invalid.");
                    return results;
                }

                int totalRows = worksheet.Dimension.End.Row;
                int totalCols = worksheet.Dimension.End.Column;
                //LogToFile($"[BULK IMPORT] Excel sheet loaded. Rows: {totalRows}, Columns: {totalCols}");

                if (totalRows < 1)
                {
                    //LogToFile("[BULK IMPORT] Error: Excel totalRows < 1.");
                    results.Add("Error: Excel file has no rows.");
                    return results;
                }

                // Row 1 is header, data starts from Row 2
                for (int row = 2; row <= totalRows; row++)
                {
                    bool isRowBlank = true;
                    int maxCol = Math.Max(11, totalCols);
                    var cols = new string[maxCol];
                    for (int col = 1; col <= maxCol; col++)
                    {
                        // Text is "" (not null) for a cell whose display format hides its value, so the
                        // old `Text?.Trim() ?? Value` never reached Value -- fall back explicitly.
                        var cellValue = NormalizeCell(worksheet.Cells[row, col].Text);
                        if (cellValue.Length == 0)
                            cellValue = NormalizeCell(worksheet.Cells[row, col].Value?.ToString());
                        cols[col - 1] = cellValue;
                        if (!string.IsNullOrWhiteSpace(cellValue))
                        {
                            isRowBlank = false;
                        }
                    }

                    if (!isRowBlank)
                    {
                        parsedRows.Add(new ParsedRow { RowNumber = row, Columns = cols });
                    }
                }
                //LogToFile($"[BULK IMPORT] Excel parsing complete. Found {parsedRows.Count} non-empty rows.");
            }
            catch (Exception ex)
            {
                //LogToFile($"[BULK IMPORT] Exception during Excel read: {ex}");
                results.Add($"Error reading Excel file: {ex.Message}");
                return results;
            }
        }
        else if (fileExtension == ".csv")
        {
            try
            {
                //LogToFile("[BULK IMPORT] Opening file as CSV...");
                using var reader = new StreamReader(excelFile.OpenReadStream());
                var header = await reader.ReadLineAsync();

                if (string.IsNullOrWhiteSpace(header))
                {
                    //LogToFile("[BULK IMPORT] Error: CSV header is empty.");
                    results.Add("Error: CSV file is empty or has an invalid header.");
                    return results;
                }

                int rowCount = 1;
                while (!reader.EndOfStream)
                {
                    rowCount++;
                    var line = await reader.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    var cols = System.Text.RegularExpressions.Regex.Split(line, ",(?=(?:[^\"]*\"[^\"]*\")*[^\"]*$)")
                                                                   .Select(x => NormalizeCell(NormalizeCell(x).Trim('"'))).ToArray();
                    parsedRows.Add(new ParsedRow { RowNumber = rowCount, Columns = cols });
                }
                //LogToFile($"[BULK IMPORT] CSV parsing complete. Found {parsedRows.Count} non-empty rows.");
            }
            catch (Exception ex)
            {
                //LogToFile($"[BULK IMPORT] Exception during CSV read: {ex}");
                results.Add($"Error reading CSV file: {ex.Message}");
                return results;
            }
        }
        else
        {
            //LogToFile($"[BULK IMPORT] Error: Invalid file format extension: '{fileExtension}'.");
            results.Add("Error: Invalid file format. Please upload an .xlsx, .xls or .csv file.");
            return results;
        }

        foreach (var parsedRow in parsedRows)
        {
            int row = parsedRow.RowNumber;
            var cols = parsedRow.Columns;

            //LogToFile($"[BULK IMPORT] Row {row}: Starting processing. Cols count: {cols.Length}");
            await using var tx = await _common.BeginTransactionAsync();
            try
            {
                if (cols.Length < 11)
                {
                    //LogToFile($"[BULK IMPORT] Row {row}: Insufficient columns ({cols.Length} < 11). Skipped.");
                    results.Add($"Row {row}: Skipped. Insufficient columns (expected 11, found {cols.Length}).");
                    await tx.RollbackAsync();
                    continue;
                }

                // New Column Order Mapping
                var docNum = cols[1].Trim();
                var title = cols[2].Trim();
                var initiatorName = cols[3].Trim();
                var version = NormalizeLegacyVersion(cols[4]);
                var docTypeName = cols[5].Trim();
                var divName = cols[6].Trim();
                var deptName = cols[7].Trim();
                var subDeptName = cols[8].Trim();
                var nextReviewDateStr = cols[9].Trim();
                var expectedFileName = cols[10].Trim();

                //LogToFile($"[BULK IMPORT] Row {row}: Mapping: DocNum='{docNum}', Title='{title}', Initiator='{initiatorName}', Version='{version}', DocType='{docTypeName}', Div='{divName}', Dept='{deptName}', SubDept='{subDeptName}', NextReviewStr='{nextReviewDateStr}', ExpectedFile='{expectedFileName}'");

                if (string.IsNullOrWhiteSpace(docNum) && string.IsNullOrWhiteSpace(title))
                {
                    //LogToFile($"[BULK IMPORT] Row {row}: Both DocNum and Title are empty. Skipped.");
                    await tx.RollbackAsync();
                    continue;
                }

                // --- Data Validation and Lookups ---

                // The File Name column is what the separately uploaded files are matched back to a
                // document by (BulkUploadDocumentFilesAsync compares it to the uploaded file's name),
                // so it has to name the same document as the Document Name column. Compared with and
                // without an extension, since the sheet may or may not include one, and a name such as
                // "Policy v1.1" has a dot that is not an extension. A blank File Name is left alone:
                // that is a metadata-only row, to be linked to a file later.
                if (!string.IsNullOrWhiteSpace(expectedFileName))
                {
                    var fileNameBase = Path.GetFileNameWithoutExtension(expectedFileName);
                    bool fileNameMatchesTitle =
                        string.Equals(expectedFileName, title, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fileNameBase, title, StringComparison.OrdinalIgnoreCase);

                    if (!fileNameMatchesTitle)
                    {
                        results.Add($"Row {row}: Skipped. File Name '{expectedFileName}' does not match Document Name '{title}'. The file name (without its extension) must be the same as the document name.");
                        await tx.RollbackAsync();
                        continue;
                    }
                }

                if (!DateTime.TryParse(nextReviewDateStr, out DateTime nextReviewDate) || nextReviewDate.Year < 2000)
                {
                    //LogToFile($"[BULK IMPORT] Row {row}: Invalid Next Review Date: '{nextReviewDateStr}'. Skipped.");
                    results.Add($"Row {row}: Skipped. Invalid Next Review Date '{nextReviewDateStr}'.");
                    await tx.RollbackAsync();
                    continue;
                }

                //LogToFile($"[BULK IMPORT] Row {row}: Querying lookup for Document Type Code where Name='{docTypeName}'");
                var docTypeCode = await _common.ExecuteScalarAsync<string>("SELECT Code FROM DocumentTypes WHERE IsDeleted=FALSE AND CompanyId = @CompanyId AND Name = @Name AND IsActive = TRUE LIMIT 1", new { CompanyId, Name = docTypeName }, tx);
                if (string.IsNullOrEmpty(docTypeCode))
                {
                    //LogToFile($"[BULK IMPORT] Row {row}: Document Type '{docTypeName}' not found. Skipped.");
                    results.Add($"Row {row}: Skipped. Document Type '{docTypeName}' not found.");
                    await tx.RollbackAsync();
                    continue;
                }

                //LogToFile($"[BULK IMPORT] Row {row}: Querying lookup for Division Code where Name='{divName}'");
                var divCode = await _common.ExecuteScalarAsync<string>("SELECT Code FROM Divisions WHERE IsDeleted=FALSE AND CompanyId = @CompanyId AND Name = @Name AND IsActive = TRUE LIMIT 1", new { CompanyId, Name = divName }, tx);
                if (string.IsNullOrEmpty(divCode))
                {
                    //LogToFile($"[BULK IMPORT] Row {row}: Division '{divName}' not found. Skipped.");
                    results.Add($"Row {row}: Skipped. Division '{divName}' not found.");
                    await tx.RollbackAsync();
                    continue;
                }

                //LogToFile($"[BULK IMPORT] Row {row}: Querying lookup for Department Code where Name='{deptName}' and DivCode='{divCode}'");
                var deptCode = await _common.ExecuteScalarAsync<string>("SELECT Code FROM Departments WHERE IsDeleted=FALSE AND CompanyId = @CompanyId AND Name = @Name AND DivisionCode = @DivCode AND IsActive = TRUE LIMIT 1", new { CompanyId, Name = deptName, DivCode = divCode }, tx);
                if (string.IsNullOrEmpty(deptCode))
                {
                    //LogToFile($"[BULK IMPORT] Row {row}: Department '{deptName}' not found in Division '{divName}'. Skipped.");
                    results.Add($"Row {row}: Skipped. Department '{deptName}' not found in Division '{divName}'.");
                    await tx.RollbackAsync();
                    continue;
                }

                //LogToFile($"[BULK IMPORT] Row {row}: Querying lookup for SubDepartment Code where Name='{subDeptName}' and DeptCode='{deptCode}'");
                //var subDeptCode = await _common.ExecuteScalarAsync<string>("SELECT Code FROM SubDepartments WHERE CompanyId = @CompanyId AND Name = @Name AND DepartmentCode = @DeptCode AND IsActive = TRUE LIMIT 1", new { CompanyId, Name = subDeptName, DeptCode = deptCode }, tx);
                //if (string.IsNullOrEmpty(subDeptCode))
                //{
                //    //LogToFile($"[BULK IMPORT] Row {row}: Sub-Department '{subDeptName}' not found in Department '{deptName}'. Skipped.");
                //    results.Add($"Row {row}: Skipped. Sub-Department '{subDeptName}' not found in Department '{deptName}'.");
                //    await tx.RollbackAsync();
                //    continue;
                //}



                string? subDeptCode = null;
                if (!string.IsNullOrWhiteSpace(subDeptName) &&
                    (subDeptName.Trim().Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
                     subDeptName.Trim().Equals("NA", StringComparison.OrdinalIgnoreCase)))
                {
                    subDeptCode = null;
                }
                else
                {
                    subDeptCode = await _common.ExecuteScalarAsync<string>("SELECT Code FROM SubDepartments WHERE CompanyId = @CompanyId AND Name = @Name AND DepartmentCode = @DeptCode AND IsActive = TRUE LIMIT 1", new { CompanyId, Name = subDeptName, DeptCode = deptCode }, tx);
                    if (string.IsNullOrEmpty(subDeptCode))
                    {
                        results.Add($"Row {row}: Skipped. Sub-Department '{subDeptName}' not found in Department '{deptName}'.");
                        await tx.RollbackAsync();
                        continue;
                    }
                }

                // --- Database Insertion / Update ---

                // Match against the Documents table by Title OR DocumentNumber. If either already
                // exists, reject the row with a warning instead of inserting or silently updating.
                //LogToFile($"[BULK IMPORT] Row {row}: Checking if document with Title='{title}' or DocumentNumber='{docNum}' already exists...");
                var existingDoc = await _common.QueryFirstOrDefaultAsync<dynamic>(
                    @"SELECT Id, DocumentNumber, Title FROM Documents
                      WHERE CompanyId = @CompanyId AND IsDeleted = FALSE
                        AND (Title = @Title OR (@DocumentNumber <> '' AND DocumentNumber = @DocumentNumber))
                      LIMIT 1",
                    new { Title = title, DocumentNumber = docNum, CompanyId }, tx);

                if (existingDoc != null)
                {
                    var docDict = (IDictionary<string, object>)existingDoc;
                    string existingDocNum = docDict["documentnumber"]?.ToString() ?? "";
                    string existingTitle = docDict["title"]?.ToString() ?? "";
                    //LogToFile($"[BULK IMPORT] Row {row}: Existing document found. DocNum: '{existingDocNum}', Title: '{existingTitle}'. Skipping.");

                    results.Add($"Row {row}: Skipped. Document ID '{docNum}' and/or Document Name '{title}' already exists (matches existing Document ID '{existingDocNum}', Document Name '{existingTitle}').");
                    await tx.RollbackAsync();
                    continue;
                }
                else
                {
                    //LogToFile($"[BULK IMPORT] Row {row}: Document not found. Performing INSERT.");
                    int newId = await _common.ExecuteScalarAsync<int>(@"
                        INSERT INTO Documents
                        (   CompanyId, DocumentNumber, DocumentTypeCode, DivisionCode, DepartmentCode,
                            SubDepartmentCode, Title, NextReviewdate, DocumentURL,
                            IsActive, IsDeleted, CreatedAt, CreatedBy, LastModifiedAt, LastModifiedBy
                        )
                        VALUES
                        (
                            @CompanyId, @DocumentNumber, @DocumentTypeCode, @DivisionCode, @DepartmentCode,
                            @SubDepartmentCode, @Title, @NextReviewDate, @ExpectedFileName,
                            TRUE, FALSE, NOW(), @UserId, NOW(), @UserId
                        )
                        RETURNING Id;", new
                    {
                        CompanyId,
                        DocumentNumber = docNum,
                        DocumentTypeCode = docTypeCode,
                        DivisionCode = string.IsNullOrEmpty(divCode) ? null : divCode,
                        DepartmentCode = string.IsNullOrEmpty(deptCode) ? null : deptCode,
                        SubDepartmentCode = string.IsNullOrEmpty(subDeptCode) ? null : subDeptCode,
                        Title = title,
                        NextReviewDate = nextReviewDate,
                        ExpectedFileName = expectedFileName,
                        UserId = empCode
                    }, tx);

                    //LogToFile($"[BULK IMPORT] Row {row}: INSERT on Documents table succeeded. New ID: {newId}. Inserting into DocumentVersions...");
                    await _common.ExecuteAsync(@"
                        INSERT INTO DocumentVersions
                        (CompanyId, DocumentId, Version, VersionType, IsActive, CreatedBy, CreatedAt, LastModifiedBy, LastModifiedAt)
                        VALUES (@CompanyId, @DocumentId, @Version, 2, TRUE, @UserId, NOW(), @UserId, NOW());",
                        new { CompanyId, DocumentId = newId, Version = version, UserId = empCode }, tx);

                    // A bulk-imported document skips the Request/approval workflow entirely --
                    // per policy it is Effective immediately, the same way DocumentVersions above
                    // is inserted straight as VersionType 2 (Effective), not 1 (Draft/pending).
                    // Without this, the document had no DocumentStateHistory row at all, so every
                    // "current state" lookup (GetApprovedEffectiveDocumentsAsync included, whose
                    // WHERE clause requires the latest state to be 'EFFECTIVE') found nothing and
                    // silently excluded it forever -- it was neither Draft nor Effective anywhere.
                    await _common.ExecuteAsync(@"
                        INSERT INTO DocumentStateHistory
                        (CompanyId, DocumentId, FromStateId, ToStateId, ChangedBy, Comments, ChangedAt)
                        VALUES
                        (@CompanyId, @DocumentId, NULL, (SELECT Id FROM DocumentStates WHERE Code = 'EFFECTIVE'), @UserId, 'Bulk imported -- Effective per policy', NOW());",
                        new { CompanyId, DocumentId = newId, UserId = empCode }, tx);

                    await tx.CommitAsync();
                    //LogToFile($"[BULK IMPORT] Row {row}: Transaction committed successfully (INSERT).");
                    // Log success physically but do not return in skipped/error list
                    LogToFile($"Row {row}: Successfully imported metadata for '{docNum}'.");
                }
            }
            catch (Exception ex)
            {
                //LogToFile($"[BULK IMPORT] Row {row}: Exception caught: {ex}");
                await tx.RollbackAsync();
                results.Add($"Row {row}: Skipped. An unexpected error occurred: {ex.Message}. StackTrace: {ex.StackTrace}");
            }
        }

        return results;
    }

    private void LogToFile(string message)
    {
        try
        {
            Console.WriteLine(message);
            var logDirectory = Path.Combine(Directory.GetCurrentDirectory(), "Logs");
            if (!Directory.Exists(logDirectory))
            {
                Directory.CreateDirectory(logDirectory);
            }
            var logPath = Path.Combine(logDirectory, "bulk_import_log.txt");
            var logLine = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
            File.AppendAllText(logPath, logLine);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[BULK IMPORT LOGGER ERROR] {ex.Message}");
        }
    }

    public async Task<List<string>> BulkUploadDocumentFilesAsync(List<IFormFile> files)
    {
        var results = new List<string>();
        if (files == null || !files.Any())
        {
            results.Add("No files provided.");
            return results;
        }

        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int CompanyId = int.Parse(_CompanyId);
        var clientIp = _clientContextService.GetClientIP();
        var empId = _utilities.GetEmpid(clientIp);
        var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

        var uploadsRoot = DmsPaths.WebRootCombine("uploads", "documents");
        if (!Directory.Exists(uploadsRoot))
            Directory.CreateDirectory(uploadsRoot);

        foreach (var file in files)
        {
            if (file.Length == 0)
            {
                results.Add($"File {file.FileName}: Empty file.");
                continue;
            }

            try
            {
                var safeFileName = Path.GetFileName(file.FileName);
                var fileExtension = Path.GetExtension(safeFileName).ToLower();

                // 1. Hybrid processing: Handle Zip archives containing legacy documents of various types
                if (fileExtension == ".zip")
                {
                    using var stream = file.OpenReadStream();
                    using var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read);

                    foreach (var entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue; // Skip directories

                        var entryExt = Path.GetExtension(entry.Name);
                        var entryNameWithoutExt = Path.GetFileNameWithoutExtension(entry.Name);

                        // Find matching document metadata by exact file name or base name
                        var docId = await _common.ExecuteScalarAsync<int?>(@"
                            SELECT Id 
                            FROM Documents 
                            WHERE CompanyId = @CompanyId 
                              AND (DocumentURL = @FileName OR DocumentURL = @FileNameWithoutExt)
                              AND IsDeleted = FALSE 
                            ORDER BY Id DESC 
                            LIMIT 1;",
                            new { CompanyId, FileName = entry.Name, FileNameWithoutExt = entryNameWithoutExt });

                        if (docId == null || docId == 0)
                        {
                            results.Add($"Zip Entry {entry.Name}: No matching metadata record found.");
                            continue;
                        }

                        var newFileName = $"{Guid.NewGuid()}{entryExt}";
                        var filePath = Path.Combine(uploadsRoot, newFileName);

                        using (var fileStream = new FileStream(filePath, FileMode.Create))
                        {
                            using var entryStream = entry.Open();
                            await entryStream.CopyToAsync(fileStream);
                        }

                        var documentUrl = $"/uploads/documents/{newFileName}";

                        await _common.ExecuteAsync(@"
                            UPDATE Documents
                            SET DocumentURL = @DocumentUrl,
                                LastModifiedAt = NOW(),
                                LastModifiedBy = @UserId
                            WHERE Id = @DocumentId;",
                            new { DocumentUrl = documentUrl, UserId = empCode, DocumentId = docId });

                        // Also on the Effective (VersionType 2) version row BulkImportDocumentMetadataAsync
                        // created -- Vw_Documents.documenturl reads that per-version copy first, since
                        // Documents.DocumentURL above is a shared pointer every later submit overwrites.
                        await _common.ExecuteAsync(@"
                            UPDATE DocumentVersions
                            SET DocumentURL = @DocumentUrl,
                                LastModifiedAt = NOW(),
                                LastModifiedBy = @UserId
                            WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND VersionType = 2;",
                            new { DocumentUrl = documentUrl, UserId = empCode, DocumentId = docId, CompanyId });

                        results.Add($"Zip Entry {entry.Name}: Successfully attached to Document ID {docId}.");
                    }
                }
                else
                {
                    // 2. Hybrid processing: Handle individual files of any type (Word, PDF, PNG, etc.)
                    var fileNameWithoutExt = Path.GetFileNameWithoutExtension(safeFileName);

                    var documentId = await _common.ExecuteScalarAsync<int?>(@"
                        SELECT Id 
                        FROM Documents 
                        WHERE CompanyId = @CompanyId 
                          AND (DocumentURL = @FileName OR DocumentURL = @FileNameWithoutExt)
                          AND IsDeleted = FALSE 
                        ORDER BY Id DESC 
                        LIMIT 1;",
                        new { CompanyId, FileName = safeFileName, FileNameWithoutExt = fileNameWithoutExt });

                    if (documentId == null || documentId == 0)
                    {
                        results.Add($"File {safeFileName}: No matching metadata record found.");
                        continue;
                    }

                    var newFileName = $"{file.FileName}{fileExtension}";
                    var filePath = Path.Combine(uploadsRoot, newFileName);

                    using (var stream = new FileStream(filePath, FileMode.Create))
                    {
                        await file.CopyToAsync(stream);
                    }

                    var documentUrl = $"/uploads/documents/{newFileName}";

                    await _common.ExecuteAsync(@"
                        UPDATE Documents
                        SET DocumentURL = @DocumentUrl,
                            LastModifiedAt = NOW(),
                            LastModifiedBy = @UserId
                        WHERE Id = @DocumentId;",
                        new { DocumentUrl = documentUrl, UserId = empCode, DocumentId = documentId });

                    // Also on the Effective (VersionType 2) version row -- see the matching
                    // comment in the Zip Entry branch above.
                    await _common.ExecuteAsync(@"
                        UPDATE DocumentVersions
                        SET DocumentURL = @DocumentUrl,
                            LastModifiedAt = NOW(),
                            LastModifiedBy = @UserId
                        WHERE DocumentId = @DocumentId AND CompanyId = @CompanyId AND VersionType = 2;",
                        new { DocumentUrl = documentUrl, UserId = empCode, DocumentId = documentId, CompanyId });

                    results.Add($"File {safeFileName}: Successfully attached to Document ID {documentId}.");
                }
            }
            catch (Exception ex)
            {
                results.Add($"File {file.FileName}: Error - {ex.Message}");
            }
        }

        return results;
    }

    public async Task<object> GetMyDocumentCountsAsync()
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            // Query 1: Counts for documents CREATED BY the current user
            var myDocumentsQuery = @"
                WITH LatestStates AS (
                    SELECT
                        dsh.DocumentId,
                        ds.Code AS StateCode,
                        ROW_NUMBER() OVER(PARTITION BY dsh.DocumentId ORDER BY dsh.ChangedAt DESC, dsh.Id DESC) as rn
                    FROM DocumentStateHistory dsh
                    JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                    WHERE dsh.CompanyId = @CompanyId
                )
                SELECT
                    COUNT(1) FILTER (WHERE ls.StateCode = 'DRAFT') AS Draft,
                    COUNT(1) FILTER (WHERE ls.StateCode = 'PENDING_APPROVAL') AS InReview,
                    COUNT(1) FILTER (WHERE ls.StateCode IN ('APPROVED', 'TRAINING_PENDING', 'EFFECTIVE')) AS Approved,
                    COUNT(1) FILTER (WHERE ls.StateCode = 'REJECTED') AS Rejected
                FROM Documents d
                JOIN LatestStates ls ON d.Id = ls.DocumentId AND ls.rn = 1
                WHERE d.CompanyId = @CompanyId
                  AND d.CreatedBy = @empCode
                  AND d.IsDeleted = FALSE;";

            var myDocumentsCounts = await _common.QueryFirstOrDefaultAsync<dynamic>(myDocumentsQuery, new { CompanyId, empCode });

            // Query 2: Counts for documents in the current user's INBOX (for approval)
            var myInboxQuery = @"
            SELECT
                COUNT(1) FILTER (WHERE we.Status = 'Running' AND wes.IsActive = TRUE AND wes.Decision IS NULL) AS Pending,
                COUNT(1) FILTER (WHERE wes.Decision = 'Approved') AS Approved,
                COUNT(1) FILTER (WHERE we.Status = 'Rejected' AND wes.Decision = 'Rejected') AS Rejected,
                COUNT(1) FILTER (WHERE we.Status = 'Reworked' AND wes.Decision = 'Reworked') AS Reworked
            FROM WorkflowExecutionSteps wes
            JOIN WorkflowExecutions we ON we.Id = wes.WorkflowExecutionId AND we.CompanyId = wes.CompanyId
            JOIN Vw_Documents d ON d.Id = we.EntityId AND d.CompanyId = we.CompanyId
            -- 👇 This JOIN is the final piece of the puzzle to match the function's logic
            LEFT JOIN DocumentRequests dr ON d.RequestId = dr.Id
            WHERE wes.CompanyId = @CompanyId 
              AND we.EntityType = 'Document'
              AND (
                wes.AssignedUserId = @empCode
                OR 
                wes.AssignedRoleId IN (
                    SELECT ejp.roleid
                    FROM public.tblempjobprofile ejp
                    INNER JOIN public.tblEmployee e ON e.empid = ejp.empid
                    WHERE e.CompanyId = @CompanyId 
                      AND TRIM(e.empcode) = @empCode 
                      AND ejp.Active = TRUE
                )
                OR 
                wes.AssignedDesignationId IN (
                    SELECT ejp.dsgid
                    FROM public.tblempjobprofile ejp
                    INNER JOIN public.tblEmployee e ON e.empid = ejp.empid
                    WHERE e.CompanyId = @CompanyId 
                      AND TRIM(e.empcode) = @empCode 
                      AND ejp.Active = TRUE
                )
              );";

            var myInboxCounts = await _common.QueryFirstOrDefaultAsync<dynamic>(myInboxQuery, new { CompanyId, empCode });

            return new
            {
                MyDocuments = myDocumentsCounts,
                MyInbox = new
                {
                    pending = myInboxCounts?.pending ?? 0,
                    approved = myInboxCounts?.approved ?? 0,
                    rejectedorreverted = (myInboxCounts?.rejected ?? 0) + (myInboxCounts?.reworked ?? 0),
                    rejected = myInboxCounts?.rejected ?? 0,
                    reworked = myInboxCounts?.reworked ?? 0
                }
            };
        }
        catch (Exception)
        {
            throw;
        }
    }

    // Every Document the current user has ever created, any status -- mirrors
    // DocumentRequestComponent.GetMyTotalRequestsAsync's shape/intent (no RequestStatus filter,
    // CreatedBy-scoped only), so an Initiator can see everything they've created regardless of
    // where it currently sits in the approval/publication pipeline.
    public async Task<PaginationResult<dynamic>> GetMyDocumentsAsync(GetDocumentDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            var whereClause = @"WHERE doc.CompanyId = @CompanyId
                AND doc.CreatedBy = @CreatedBy
                AND doc.IsDeleted = FALSE
                AND (@DivisionCode IS NULL OR @DivisionCode = '' OR doc.DivisionCode = @DivisionCode)
                AND (@DepartmentCode IS NULL OR @DepartmentCode = '' OR doc.DepartmentCode = @DepartmentCode)
                AND (@SubDepartmentCode IS NULL OR @SubDepartmentCode = '' OR doc.SubDepartmentCode = @SubDepartmentCode)
                AND (@BusinessDomainCode IS NULL OR @BusinessDomainCode = '' OR doc.BusinessDomainCode = @BusinessDomainCode)
                AND (@DocumentTypeCode IS NULL OR @DocumentTypeCode = '' OR doc.DocumentTypeCode = @DocumentTypeCode)
                -- Exclude Documents still sitting in Draft (DocumentStates.Id = 1) -- this tab
                -- is for tracking submitted work, not in-progress drafts never sent anywhere.
                AND (
                    SELECT ds.Id
                    FROM DocumentStateHistory dsh
                    JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                    WHERE dsh.DocumentId = doc.Id
                    ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                ) <> 1";

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@"
                AND (
                    UPPER(doc.Title) LIKE '%{search}%'
                    OR UPPER(doc.DocumentNumber) LIKE '%{search}%'
                )";
            }

            // Sorting (whitelisted to avoid SQL Injection)
            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "TITLE" => "doc.Title",
                "DOCUMENTNUMBER" => "doc.DocumentNumber",
                "CREATEDAT" => "doc.CreatedAt",
                "CREATEDBY" => "doc.CreatedBy",
                "LASTMODIFIEDAT" => "doc.LastModifiedAt",
                "LASTMODIFIEDBY" => "doc.LastModifiedBy",
                _ => "doc.CreatedAt"
            };

            string sortDirection = input.SortBy?.ToUpper() == "ASC" ? "ASC" : "DESC";

            int offset = (input.PageNumber - 1) * input.PageSize;

            var dataSql = $@"
                SELECT DISTINCT
                    doc.*,
                    dv.Version,
                    (SELECT ds.Name
                     FROM DocumentStateHistory dsh
                     JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                     WHERE dsh.DocumentId = doc.Id
                     ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1) AS CurrentStatus,
                    -- The client asked for this specifically on the Obsoletion workflow --
                    -- CompleteObsoletionAsync's own DocumentStateHistory insert into 'OBSOLETE'
                    -- is the only record of when that happened, so that row's own ChangedAt is
                    -- the obsoletion date. NULL for a document never obsoleted.
                    (SELECT dsh3.ChangedAt
                     FROM DocumentStateHistory dsh3
                     JOIN DocumentStates ds3 ON ds3.Id = dsh3.ToStateId
                     WHERE dsh3.DocumentId = doc.Id AND ds3.Code = 'OBSOLETE'
                     ORDER BY dsh3.ChangedAt DESC, dsh3.Id DESC LIMIT 1) AS ObsoletionDate,
                    COALESCE(cn.EmployeeName, doc.CreatedBy) AS CreatedByName,
                    COALESCE(mn.EmployeeName, doc.LastModifiedBy) AS LastModifiedByName,
                    pend.CurrentAssignedUser,
                    pend.CurrentAssignedUserId,
                    pend.CurrentStepOrder,
                    prevver.CreatedAt AS PreviousVersionCreatedOn,
                    COALESCE(
                        NULLIF(LTRIM(RTRIM(COALESCE(prevemp.firstname, '') || ' ' || COALESCE(prevemp.midname, '') || ' ' || COALESCE(prevemp.lastname, ''))), ''),
                        prevver.CreatedBy
                    )::character varying AS PreviousVersionCreatedBy
                -- Vw_Documents_All, not Vw_Documents: obsoleting a document sets IsActive = FALSE, which
                -- Vw_Documents hides, so an obsoleted document used to vanish from this tab. The client
                -- wants it listed here (see db-changes-2026-10-06-my-documents-obsolete.sql).
                FROM Vw_Documents_All doc
                -- The version before this one -- what this record supersedes. Same rule as every other
                -- grid that shows these two columns: order the document's versions by number and take
                -- the second, so it reads the same before and after the successor is authorised.
                -- Reverted attempts are skipped; one an approver sent back was never in force.
                LEFT JOIN LATERAL (
                    SELECT v.CreatedAt, v.CreatedBy
                    FROM DocumentVersions v
                    WHERE v.DocumentId = doc.Id
                      AND v.CompanyId = doc.CompanyId
                      AND COALESCE(v.IsDeleted, FALSE) = FALSE
                      AND COALESCE(v.ArchiveReason, '') <> 'Reverted'
                    ORDER BY
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 1)::int ELSE -1 END DESC,
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 2)::int ELSE -1 END DESC,
                        v.Id DESC
                    OFFSET 1 LIMIT 1
                ) prevver ON TRUE
                LEFT JOIN public.tblEmployee prevemp ON LTRIM(RTRIM(prevemp.empcode::text), '0') = LTRIM(RTRIM(prevver.CreatedBy::text), '0')
                LEFT JOIN LATERAL (
                    -- The live version. An obsoleted document has none -- obsoleting archives its version
                    -- row (IsActive = FALSE, ArchiveReason = 'Obsoleted') -- so its Version column was blank;
                    -- fall back to the version that was retired, which is what the person wants to read.
                    SELECT Version FROM DocumentVersions
                    WHERE DocumentId = doc.Id AND CompanyId = doc.CompanyId
                      AND (IsActive = TRUE OR ArchiveReason = 'Obsoleted')
                    ORDER BY IsActive DESC, CreatedAt DESC LIMIT 1
                ) dv ON TRUE
                -- Who the document is waiting on right now, so this tab can say it the way the
                -- Request side's ""My Requests Pending Approval"" does. The step is the active one
                -- with no decision recorded yet -- 'Pending Approval' as a status only says the
                -- document is somewhere in a workflow, not with whom.
                --
                -- LATERAL ... LIMIT 1 rather than a join: a document can have several steps and a
                -- plain join would multiply the row. Falls back to the raw employee code when the
                -- approver has no record in Vw_EmployeeNames (true of one approver in this data) --
                -- a code the user can look up beats an empty cell.
                LEFT JOIN LATERAL (
                    SELECT
                        COALESCE(en.EmployeeName, wes.AssignedUserId) AS CurrentAssignedUser,
                        wes.AssignedUserId                            AS CurrentAssignedUserId,
                        wes.StepOrder                                 AS CurrentStepOrder
                    FROM WorkflowExecutionSteps wes
                    JOIN WorkflowExecutions we
                         ON we.CompanyId = wes.CompanyId
                        AND we.Id = wes.WorkflowExecutionId
                    LEFT JOIN Vw_EmployeeNames en
                         ON en.CleanEmpCode = LTRIM(wes.AssignedUserId::text, '0')
                    WHERE we.CompanyId = doc.CompanyId
                      AND we.EntityType = 'Document'
                      AND we.EntityId = doc.Id
                      AND wes.IsActive = TRUE
                      AND COALESCE(NULLIF(TRIM(wes.Decision), ''), NULL) IS NULL
                    ORDER BY wes.StepOrder
                    LIMIT 1
                ) pend ON TRUE
                LEFT JOIN Vw_EmployeeNames cn ON cn.CleanEmpCode = LTRIM(doc.CreatedBy::text, '0')
                LEFT JOIN Vw_EmployeeNames mn ON mn.CleanEmpCode = LTRIM(doc.LastModifiedBy::text, '0')
                {whereClause}
                ORDER BY {sortColumn} {sortDirection}
                OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            var countSql = $@"SELECT COUNT(DISTINCT doc.Id) FROM Vw_Documents_All doc {whereClause};";

            var queryParams = new
            {
                CompanyId,
                CreatedBy = empCode,
                input.DivisionCode,
                input.DepartmentCode,
                input.SubDepartmentCode,
                input.BusinessDomainCode,
                input.DocumentTypeCode
            };

            var items = (await _common.QueryAsync<dynamic>(dataSql, queryParams)).ToList();
            var totalCount = await _common.ExecuteScalarAsync<int>(countSql, queryParams);

            return new PaginationResult<dynamic>
            {
                Items = items,
                TotalCount = totalCount
            };
        }
        catch (Exception)
        {
            throw new CustomException("Failed to fetch your documents.", 500);
        }
    }

    // Badge count for the "My Documents" tab -- mirrors GetMyDocumentsAsync's CreatedBy/
    // IsDeleted/non-Draft scope, but always the overall total (not scoped to any
    // cabinet/document-type filters, which only apply to the paginated list view).
    public async Task<int> GetMyDocumentsCountAsync()
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            var countSql = @"SELECT COUNT(DISTINCT doc.Id) FROM Vw_Documents_All doc
                WHERE doc.CompanyId = @CompanyId
                AND doc.CreatedBy = @CreatedBy
                AND doc.IsDeleted = FALSE
                AND (
                    SELECT ds.Id
                    FROM DocumentStateHistory dsh
                    JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                    WHERE dsh.DocumentId = doc.Id
                    ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                ) <> 1;";

            return await _common.ExecuteScalarAsync<int>(countSql, new { CompanyId, CreatedBy = empCode });
        }
        catch (Exception)
        {
            throw new CustomException("Failed to fetch your documents count.", 500);
        }
    }

    // The exact complement of GetMyDocumentsAsync: every Document the user created that is still
    // in DRAFT (DocumentStates.Id = 1) -- what "My Documents" deliberately excludes. Two kinds of
    // row land here and the tab shows both, distinguished only by IsReworked:
    //   * never submitted -- its only DRAFT DocumentStateHistory row is the one
    //     CreateBareDocumentForSubmissionAsync writes, with WorkflowExecutionId NULL;
    //   * submitted then sent back for rework -- SendBackForReworkAsync writes a SECOND
    //     DRAFT-transition row carrying the reverting WorkflowExecutionId, so that column being
    //     non-null is what tells the two apart (same idiom PromoteVersionAfterReworkAsync's
    //     wasReworkedCount already uses).
    // Distribution hydration mirrors GetEffectiveDocumentsForRevisionAsync's step 3️⃣/4️⃣/5️⃣
    // verbatim (Document-scoped tables, aliased back to DocumentRequestId so the shared DTOs
    // don't change) because the detail panel prefills from these fields on row click.
    public async Task<PaginationResult<DraftDocumentDto>> GetMyDraftDocumentsAsync(GetDocumentDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            var whereClause = @"WHERE doc.CompanyId = @CompanyId
                AND doc.CreatedBy = @CreatedBy
                AND doc.IsDeleted = FALSE
                AND (@DivisionCode IS NULL OR @DivisionCode = '' OR doc.DivisionCode = @DivisionCode)
                AND (@DepartmentCode IS NULL OR @DepartmentCode = '' OR doc.DepartmentCode = @DepartmentCode)
                AND (@SubDepartmentCode IS NULL OR @SubDepartmentCode = '' OR doc.SubDepartmentCode = @SubDepartmentCode)
                AND (@BusinessDomainCode IS NULL OR @BusinessDomainCode = '' OR doc.BusinessDomainCode = @BusinessDomainCode)
                AND (@DocumentTypeCode IS NULL OR @DocumentTypeCode = '' OR doc.DocumentTypeCode = @DocumentTypeCode)
                AND (
                    SELECT ds.Id
                    FROM DocumentStateHistory dsh
                    JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                    WHERE dsh.DocumentId = doc.Id
                    ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                ) = 1
                AND (
                    -- A document the user created directly: there was no Request, so reaching
                    -- DRAFT can only mean they drafted it themselves.
                    doc.RequestId IS NULL

                    -- Sent back for rework. Belongs here whatever its origin -- that is the
                    -- Reverted half of this tab. A DRAFT transition carrying a
                    -- WorkflowExecutionId is what separates a revert from a never-submitted
                    -- draft (the same idiom IsReworked uses).
                    OR EXISTS (
                        SELECT 1 FROM DocumentStateHistory rw
                        WHERE rw.CompanyId = doc.CompanyId
                          AND rw.DocumentId = doc.Id
                          AND rw.ToStateId = 1
                          AND rw.WorkflowExecutionId IS NOT NULL
                    )

                    -- Created from an approved Request and since saved as a draft by the user.
                    -- SaveDocumentAsDraftAsync sets LastModifiedAt = NOW(), so this only
                    -- becomes true once they have actually worked on it. Without this the
                    -- document appeared the moment its Request was approved --
                    -- CreateDocumentFromApprovedRequestAsync creates it in DRAFT -- so a
                    -- request the user had not yet started drafting showed up as their draft.
                    OR doc.LastModifiedAt > doc.CreatedAt
                )";

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@"
                AND (
                    UPPER(doc.Title) LIKE '%{search}%'
                    OR UPPER(doc.DocumentNumber) LIKE '%{search}%'
                )";
            }

            // Sorting (whitelisted to avoid SQL Injection)
            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "TITLE" => "doc.Title",
                "DOCUMENTNAME" => "doc.Title",
                "DOCUMENTNUMBER" => "doc.DocumentNumber",
                "CREATEDAT" => "doc.CreatedAt",
                "CREATEDBY" => "doc.CreatedBy",
                "LASTMODIFIEDAT" => "doc.LastModifiedAt",
                "LASTMODIFIEDBY" => "doc.LastModifiedBy",
                _ => "doc.CreatedAt"
            };

            string sortDirection = input.SortBy?.ToUpper() == "ASC" ? "ASC" : "DESC";

            int offset = (input.PageNumber - 1) * input.PageSize;

            var dataSql = $@"
                SELECT doc.*,
                    -- DRT-0001/0002/0003: lets the draft screen word its success toast
                    -- (Created / Revised / Obsoleted). Not exposed by Vw_Documents.
                    (SELECT rawd.ActivityTypeCode FROM Documents rawd
                     WHERE rawd.Id = doc.Id AND rawd.CompanyId = doc.CompanyId) AS ActivityTypeCode,
                    (SELECT ds.Name
                     FROM DocumentStateHistory dsh
                     JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                     WHERE dsh.DocumentId = doc.Id
                     ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1) AS CurrentStatus,
                    EXISTS(
                        SELECT 1 FROM DocumentStateHistory rw
                        WHERE rw.CompanyId = doc.CompanyId
                          AND rw.DocumentId = doc.Id
                          AND rw.ToStateId = 1
                          AND rw.WorkflowExecutionId IS NOT NULL
                    ) AS IsReworked,
                    prevver.CreatedAt AS PreviousVersionCreatedOn,
                    COALESCE(
                        NULLIF(LTRIM(RTRIM(COALESCE(prevemp.firstname, '') || ' ' || COALESCE(prevemp.midname, '') || ' ' || COALESCE(prevemp.lastname, ''))), ''),
                        prevver.CreatedBy
                    )::character varying AS PreviousVersionCreatedBy
                FROM Vw_Documents doc
                -- The version before this one -- what this record supersedes. Same rule as every other
                -- grid that shows these two columns: order the document's versions by number and take
                -- the second, so it reads the same before and after the successor is authorised.
                -- Reverted attempts are skipped; one an approver sent back was never in force.
                LEFT JOIN LATERAL (
                    SELECT v.CreatedAt, v.CreatedBy
                    FROM DocumentVersions v
                    WHERE v.DocumentId = doc.Id
                      AND v.CompanyId = doc.CompanyId
                      AND COALESCE(v.IsDeleted, FALSE) = FALSE
                      AND COALESCE(v.ArchiveReason, '') <> 'Reverted'
                    ORDER BY
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 1)::int ELSE -1 END DESC,
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 2)::int ELSE -1 END DESC,
                        v.Id DESC
                    OFFSET 1 LIMIT 1
                ) prevver ON TRUE
                LEFT JOIN public.tblEmployee prevemp ON LTRIM(RTRIM(prevemp.empcode::text), '0') = LTRIM(RTRIM(prevver.CreatedBy::text), '0')
                {whereClause}
                ORDER BY {sortColumn} {sortDirection}
                OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            var countSql = $@"SELECT COUNT(1) FROM Vw_Documents doc {whereClause};";

            var queryParams = new
            {
                CompanyId,
                CreatedBy = empCode,
                input.DivisionCode,
                input.DepartmentCode,
                input.SubDepartmentCode,
                input.BusinessDomainCode,
                input.DocumentTypeCode
            };

            var dynamicRows = await _common.QueryAsync<dynamic>(dataSql, queryParams);
            var totalCount = await _common.ExecuteScalarAsync<int>(countSql, queryParams);

            var documents = new List<DraftDocumentDto>();
            foreach (var row in dynamicRows)
            {
                var dict = row as IDictionary<string, object>;
                if (dict == null) continue;

                documents.Add(new DraftDocumentDto
                {
                    Id = GetValue<int>(dict, "id"),
                    CompanyId = GetValue<int>(dict, "companyid"),
                    Company = GetValue<string>(dict, "company"),
                    DocumentNumber = GetValue<string>(dict, "documentnumber"),
                    RequestId = GetValue<int>(dict, "requestid"),
                    ParentDocumentId = GetValue<int>(dict, "parentdocumentid"),
                    DocumentId = GetValue<int>(dict, "id"),
                    DocumentType = GetValue<string>(dict, "documenttype"),
                    DocumentTypeCode = GetValue<string>(dict, "documenttypecode"),
                    DocumentName = GetValue<string>(dict, "title"),
                    Justification = GetValue<string>(dict, "justification"),
                    ActivityTypeCode = GetValue<string>(dict, "activitytypecode"),
                    Division = GetValue<string>(dict, "division"),
                    DivisionCode = GetValue<string>(dict, "divisioncode"),
                    Department = GetValue<string>(dict, "department"),
                    DepartmentCode = GetValue<string>(dict, "departmentcode"),
                    SubDepartment = GetValue<string>(dict, "subdepartment"),
                    SubDepartmentCode = GetValue<string>(dict, "subdepartmentcode"),
                    BusinessDomain = GetValue<string>(dict, "businessdomain"),
                    BusinessDomainCode = GetValue<string>(dict, "businessdomaincode"),
                    NextReviewDate = GetValue<DateTime?>(dict, "nextreviewdate")?.ToString("yyyy-MM-dd") ?? string.Empty,
                    DocumentURL = GetValue<string>(dict, "documenturl"),
                    VersionContent = GetValue<string>(dict, "versioncontent"),
                    Version = GetValue<string>(dict, "version"),
                    VersionType = GetValue<string>(dict, "versiontype"),
                    ChangeDescription = GetValue<string>(dict, "changedescription"),
                    CurrentStatus = GetValue<string>(dict, "currentstatus"),
                    IsReworked = GetValue<bool>(dict, "isreworked"),
                    IsActive = GetValue<bool>(dict, "isactive"),
                    IsDeleted = GetValue<bool>(dict, "isdeleted"),
                    CreatedAt = GetValue<DateTime?>(dict, "createdat")?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty,
                    CreatedBy = GetValue<string>(dict, "createdby"),
                    LastModifiedAt = GetValue<DateTime?>(dict, "lastmodifiedat")?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty,
                    LastModifiedBy = GetValue<string>(dict, "lastmodifiedby"),
                    CreatedByName = GetValue<string>(dict, "createdbyname"),
                    LastModifiedByName = GetValue<string>(dict, "lastmodifiedbyname"),
                    // Copied across like everything else here -- this query reads rows as dynamic
                    // and builds the DTO by hand, so a column that is selected but not copied is
                    // dropped without trace.
                    PreviousVersionCreatedOn = GetValue<DateTime?>(dict, "previousversioncreatedon"),
                    PreviousVersionCreatedBy = GetValue<string>(dict, "previousversioncreatedby")
                });
            }

            if (!documents.Any())
                return new PaginationResult<DraftDocumentDto>
                {
                    Items = new List<DraftDocumentDto>(),
                    TotalCount = 0
                };

            var documentIds = documents.Select(x => x.Id).ToArray();

            var (roleDistributions, userDistributions) =
                await LoadDocumentDistributionsAsync(CompanyId, documentIds);

            // See DMSUtilities.CollapseAnyRoleGroups -- a Reverted document was already submitted
            // once, which expanded any "Any role" picks into concrete per-role rows; collapsing
            // them back for display makes a resumed Reverted draft look like a never-submitted one.
            foreach (var document in documents)
            {
                var rawDistributionList = roleDistributions
                    .Where(x => x.DocumentRequestId == document.Id)
                    .ToList();
                document.DistributionList = await RoleCabinetMappingQueries.CollapseAnyRoleGroupsAsync(_common, CompanyId, rawDistributionList);

                document.UserList = userDistributions
                    .Where(x => x.DocumentRequestId == document.Id)
                    .ToList();
            }

            return new PaginationResult<DraftDocumentDto>
            {
                Items = documents,
                TotalCount = totalCount
            };
        }
        catch (Exception)
        {
            throw new CustomException("Failed to fetch your draft documents.", 500);
        }
    }

    // Badge count for the "Document Draft" tab -- same scope as GetMyDraftDocumentsAsync minus the
    // cabinet/document-type filters, matching GetMyDocumentsCountAsync's convention.
    public async Task<int> GetMyDraftDocumentsCountAsync()
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            var countSql = @"SELECT COUNT(1) FROM Vw_Documents doc
                WHERE doc.CompanyId = @CompanyId
                AND doc.CreatedBy = @CreatedBy
                AND doc.IsDeleted = FALSE
                AND (
                    SELECT ds.Id
                    FROM DocumentStateHistory dsh
                    JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                    WHERE dsh.DocumentId = doc.Id
                    ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                ) = 1
                AND (
                    -- A document the user created directly: there was no Request, so reaching
                    -- DRAFT can only mean they drafted it themselves.
                    doc.RequestId IS NULL

                    -- Sent back for rework. Belongs here whatever its origin -- that is the
                    -- Reverted half of this tab. A DRAFT transition carrying a
                    -- WorkflowExecutionId is what separates a revert from a never-submitted
                    -- draft (the same idiom IsReworked uses).
                    OR EXISTS (
                        SELECT 1 FROM DocumentStateHistory rw
                        WHERE rw.CompanyId = doc.CompanyId
                          AND rw.DocumentId = doc.Id
                          AND rw.ToStateId = 1
                          AND rw.WorkflowExecutionId IS NOT NULL
                    )

                    -- Created from an approved Request and since saved as a draft by the user.
                    -- SaveDocumentAsDraftAsync sets LastModifiedAt = NOW(), so this only
                    -- becomes true once they have actually worked on it. Without this the
                    -- document appeared the moment its Request was approved --
                    -- CreateDocumentFromApprovedRequestAsync creates it in DRAFT -- so a
                    -- request the user had not yet started drafting showed up as their draft.
                    OR doc.LastModifiedAt > doc.CreatedAt
                );";

            return await _common.ExecuteScalarAsync<int>(countSql, new { CompanyId, CreatedBy = empCode });
        }
        catch (Exception)
        {
            throw new CustomException("Failed to fetch your draft documents count.", 500);
        }
    }

    // Excel export for the "My Documents" tab (create-update-document) -- mirrors
    // GetMyDocumentsAsync's scope (CreatedBy + IsDeleted = FALSE + non-Draft, same optional
    // cabinet/document-type filters) and the columns my-documents.ts's grid shows, following
    // the same EPPlus pattern as this file's own ExportMyDocumentsAsync below (which exports a
    // different dataset -- the "My Approvals" inbox, not documents the user created).
    public async Task<byte[]> ExportMyDocumentsListAsync(GetDocumentDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            var whereClause = @"WHERE doc.CompanyId = @CompanyId
                AND doc.CreatedBy = @CreatedBy
                AND doc.IsDeleted = FALSE
                AND (@DivisionCode IS NULL OR @DivisionCode = '' OR doc.DivisionCode = @DivisionCode)
                AND (@DepartmentCode IS NULL OR @DepartmentCode = '' OR doc.DepartmentCode = @DepartmentCode)
                AND (@SubDepartmentCode IS NULL OR @SubDepartmentCode = '' OR doc.SubDepartmentCode = @SubDepartmentCode)
                AND (@BusinessDomainCode IS NULL OR @BusinessDomainCode = '' OR doc.BusinessDomainCode = @BusinessDomainCode)
                AND (@DocumentTypeCode IS NULL OR @DocumentTypeCode = '' OR doc.DocumentTypeCode = @DocumentTypeCode)
                AND (
                    SELECT ds.Id
                    FROM DocumentStateHistory dsh
                    JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                    WHERE dsh.DocumentId = doc.Id
                    ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                ) <> 1";

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@"
                AND (
                    UPPER(doc.Title) LIKE '%{search}%'
                    OR UPPER(doc.DocumentNumber) LIKE '%{search}%'
                )";
            }

            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "TITLE" => "doc.Title",
                "DOCUMENTNUMBER" => "doc.DocumentNumber",
                "CREATEDAT" => "doc.CreatedAt",
                "CREATEDBY" => "doc.CreatedBy",
                "LASTMODIFIEDAT" => "doc.LastModifiedAt",
                "LASTMODIFIEDBY" => "doc.LastModifiedBy",
                _ => "doc.CreatedAt"
            };

            string sortDirection = input.SortBy?.ToUpper() == "ASC" ? "ASC" : "DESC";

            // Which of the 4 cabinet levels are actually enabled for this company. The grid
            // hides a disabled level entirely, but this export listed all 4 unconditionally, so a
            // company with Business Domain switched off still got a Business Domain column in the
            // downloaded .xlsx. Mirrors ExportMyDocumentsAsync below, which already did this.
            var activeCabinetLevels = (await _common.QueryAsync<string>(@"
                SELECT Name FROM CabinetStructureTabsConfig
                WHERE CompanyId = @CompanyId AND IsActive = TRUE AND IsDeleted = FALSE;",
                new { CompanyId })).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Punctuation and spacing are stripped from both sides before comparing. The configured
            // names are free text -- this company's row is literally "Sub-Department" -- and a
            // plain StartsWith("SubDepartment") never matched it, so an enabled Sub-Department was
            // silently missing from the workbook while the grid showed it. Matching on letters and
            // digits alone means "Sub-Department", "Sub Department" and "SubDepartment" all count
            // as the same level.
            static string LevelKey(string? name) =>
                new string((name ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

            bool HasLevel(string level) =>
                activeCabinetLevels.Any(n => LevelKey(n).StartsWith(LevelKey(level), StringComparison.Ordinal));

            bool showDivision = HasLevel("Division");
            bool showDepartment = HasLevel("Department");
            bool showSubDepartment = HasLevel("SubDepartment");
            bool showBusinessDomain = HasLevel("BusinessDomain");

            // Headers are derived from whichever columns this SELECT returns, so leaving a
            // disabled level out here is enough to drop it from the workbook too.
            var cabinetColumnsSql = string.Concat(
                showDivision ? @",doc.Division AS ""Division""" : "",
                showDepartment ? @",doc.Department AS ""Department""" : "",
                showSubDepartment ? @",doc.SubDepartment AS ""Sub-Department""" : "",
                showBusinessDomain ? @",doc.BusinessDomain AS ""Business Domain""" : "");

            // No DISTINCT here: Postgres rejects SELECT DISTINCT + ORDER BY once the ordered
            // column (CreatedAt) is only exposed in transformed form (TO_CHAR) -- "for SELECT
            // DISTINCT, ORDER BY expressions must appear in select list".
            var dataSql = $@"SELECT
                    doc.DocumentNumber AS ""Document Number"",
                    doc.DocumentType AS ""Document Type"",
                    doc.Title AS ""Document Title"",
                    dv.Version AS ""Version""{cabinetColumnsSql},
                    (SELECT ds.Name
                     FROM DocumentStateHistory dsh
                     JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                     WHERE dsh.DocumentId = doc.Id
                     ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1) AS ""Status"",
                    COALESCE(pend.CurrentAssignedUser, '') AS ""Pending with"",
                    COALESCE(cn.EmployeeName, doc.CreatedBy) AS ""Created By"",
                    TO_CHAR(doc.CreatedAt, 'Mon DD, YYYY HH24:MI:SS') AS ""Created On"",
                    COALESCE(mn.EmployeeName, doc.LastModifiedBy) AS ""Last Modified By"",
                    TO_CHAR(doc.LastModifiedAt, 'Mon DD, YYYY HH24:MI:SS') AS ""Last Modified On""
                FROM Vw_Documents doc
                LEFT JOIN LATERAL (
                    -- The live version. An obsoleted document has none -- obsoleting archives its version
                    -- row (IsActive = FALSE, ArchiveReason = 'Obsoleted') -- so its Version column was blank;
                    -- fall back to the version that was retired, which is what the person wants to read.
                    SELECT Version FROM DocumentVersions
                    WHERE DocumentId = doc.Id AND CompanyId = doc.CompanyId
                      AND (IsActive = TRUE OR ArchiveReason = 'Obsoleted')
                    ORDER BY IsActive DESC, CreatedAt DESC LIMIT 1
                ) dv ON TRUE
                -- Same ""Pending with"" the grid shows (see GetMyDocumentsAsync): the active step
                -- with no decision recorded yet. LATERAL ... LIMIT 1 so a document with several
                -- steps still exports as one row.
                LEFT JOIN LATERAL (
                    SELECT COALESCE(en.EmployeeName, wes.AssignedUserId) AS CurrentAssignedUser
                    FROM WorkflowExecutionSteps wes
                    JOIN WorkflowExecutions we
                         ON we.CompanyId = wes.CompanyId
                        AND we.Id = wes.WorkflowExecutionId
                    LEFT JOIN Vw_EmployeeNames en
                         ON en.CleanEmpCode = LTRIM(wes.AssignedUserId::text, '0')
                    WHERE we.CompanyId = doc.CompanyId
                      AND we.EntityType = 'Document'
                      AND we.EntityId = doc.Id
                      AND wes.IsActive = TRUE
                      AND COALESCE(NULLIF(TRIM(wes.Decision), ''), NULL) IS NULL
                    ORDER BY wes.StepOrder
                    LIMIT 1
                ) pend ON TRUE
                LEFT JOIN Vw_EmployeeNames cn ON cn.CleanEmpCode = LTRIM(doc.CreatedBy::text, '0')
                LEFT JOIN Vw_EmployeeNames mn ON mn.CleanEmpCode = LTRIM(doc.LastModifiedBy::text, '0')
                {whereClause}
                ORDER BY {sortColumn} {sortDirection};";

            var queryParams = new
            {
                CompanyId,
                CreatedBy = empCode,
                input.DivisionCode,
                input.DepartmentCode,
                input.SubDepartmentCode,
                input.BusinessDomainCode,
                input.DocumentTypeCode
            };

            var items = await _common.QueryAsync<dynamic>(dataSql, queryParams);

            if (!items.Any())
            {
                return Array.Empty<byte>();
            }

            var headers = ((IDictionary<string, object>)items.First()).Keys.ToList();

            using var package = new ExcelPackage();
            var worksheet = package.Workbook.Worksheets.Add("Documents");

            for (int col = 0; col < headers.Count; col++)
            {
                worksheet.Cells[1, col + 1].Value = headers[col];
            }
            using (var headerRange = worksheet.Cells[1, 1, 1, headers.Count])
            {
                headerRange.Style.Font.Bold = true;
            }

            int rowIndex = 2;
            foreach (var row in items)
            {
                var dict = (IDictionary<string, object>)row;
                for (int col = 0; col < headers.Count; col++)
                {
                    worksheet.Cells[rowIndex, col + 1].Value = dict[headers[col]]?.ToString() ?? "";
                }
                rowIndex++;
            }

            worksheet.Cells[worksheet.Dimension.Address].AutoFitColumns(10, 60);

            return await package.GetAsByteArrayAsync();
        }
        catch (Exception)
        {
            throw new CustomException("Failed to export data.", 500);
        }
    }

    public async Task<byte[]> ExportMyDocumentsAsync(GetDocumentDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            var clientIp = _clientContextService.GetClientIP();
            int CompanyId = int.Parse(_CompanyId);
            var empId = _utilities.GetEmpid(clientIp);
            var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

            var whereClause = "WHERE 1=1";

            // Search
            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@"
                AND (
                    UPPER(DocumentName) LIKE '%{search}%'
                    OR UPPER(RequestNumber) LIKE '%{search}%'
                )";
            }

            // Sorting (whitelisted to avoid SQL Injection)
            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "TITLE" => "Title",
                "DOCUMENTNUMBER" => "DocumentNumber",
                "CREATEDAT" => "CreatedAt",
                "CREATEDBY" => "CreatedBy",
                "LASTMODIFIEDAT" => "LastModifiedAt",
                "LASTMODIFIEDBY" => "LastModifiedBy",
                _ => "CreatedAt"
            };


            string sortDirection = input.SortBy?.ToUpper() == "DESC" ? "DESC" : "ASC";


            var dataSql = $@"SELECT * FROM fn_get_my_inbox_documents(
                    @CompanyId,
                    @UserId,
                    @RequestStatus,
                    @DivisionCode,
                    @DepartmentCode,
                    @SubDepartmentCode,
                    @BusinessDomainCode,
                    @DocumentTypeCode
                )
                {whereClause}
                ORDER BY {sortColumn} {sortDirection} ;";

            var queryParams = new
            {
                CompanyId,
                UserId = empCode,
                input.RequestStatus,
                input.DivisionCode,
                input.DepartmentCode,
                input.SubDepartmentCode,
                input.BusinessDomainCode,
                input.DocumentTypeCode
            };


            var requests = (await _common.QueryAsync<AllDocumentDto>(dataSql, queryParams)).ToList();
            if (!requests.Any())
            {
                return Array.Empty<byte>();
            }

            // Which of the 4 cabinet levels are actually enabled for this company (the grid
            // itself already hides a disabled level's column entirely -- see the
            // activeLevelDefs filter in my-approval-document.ts -- but this export used to
            // include all 4 unconditionally, e.g. showing a "Business Domain" column for
            // companies that have that level turned off).
            var activeCabinetLevels = (await _common.QueryAsync<string>(@"
                SELECT Name FROM CabinetStructureTabsConfig
                WHERE CompanyId = @CompanyId AND IsActive = TRUE AND IsDeleted = FALSE;",
                new { CompanyId })).ToHashSet(StringComparer.OrdinalIgnoreCase);

            bool showDivision = activeCabinetLevels.Contains("Division1111") || activeCabinetLevels.Any(n => n.StartsWith("Division", StringComparison.OrdinalIgnoreCase));
            bool showDepartment = activeCabinetLevels.Any(n => n.StartsWith("Department", StringComparison.OrdinalIgnoreCase));
            bool showSubDepartment = activeCabinetLevels.Any(n => n.StartsWith("SubDepartment", StringComparison.OrdinalIgnoreCase));
            bool showBusinessDomain = activeCabinetLevels.Any(n => n.StartsWith("BusinessDomain", StringComparison.OrdinalIgnoreCase));

            // Limited to the same columns the "My Approvals – Documents" grid shows
            // (leadingColumnDefs/trailingColumnDefs in my-approval-document.ts) instead of every
            // internal field on AllDocumentDto (ExecutionId, StepId, draftFileUrl, etc.) — the
            // export previously dumped 30 raw columns, most of which never appear on screen, and
            // was even missing "Justification", which does.
            var headers = new List<string>
            {
                "Document Type", "Document ID", "Document Name", "Rationale", "Company",
                "Proposed Document Number", "Proposed Version Number",
            };
            if (showDivision) headers.Add("Division");
            if (showDepartment) headers.Add("Department");
            if (showSubDepartment) headers.Add("Sub-Department");
            if (showBusinessDomain) headers.Add("Business Domain");
            headers.AddRange(new[]
            {
                "Date of Creation", "Requested By", "Requested On",
                "Previous Version Created By", "Previous Version Created On"
            });

            // Real .xlsx via EPPlus (bold header row, auto-fit column widths) -- see
            // DocumentRequestComponent.ExportMyInboxRequestsAsync for the matching Request-side
            // export and why this replaced a plain-CSV StringBuilder.
            using var package = new ExcelPackage();
            var worksheet = package.Workbook.Worksheets.Add("Documents");

            for (int col = 0; col < headers.Count; col++)
            {
                worksheet.Cells[1, col + 1].Value = headers[col];
            }
            using (var headerRange = worksheet.Cells[1, 1, 1, headers.Count])
            {
                headerRange.Style.Font.Bold = true;
            }

            int rowIndex = 2;
            foreach (var row in requests)
            {
                // Exactly 7 values here, matching the 7 fixed headers above 1-for-1 (Document
                // Type, Document ID, Document Name, Justification, Company, Proposed Document
                // Number, Proposed Version Number). This used to also include row.RequestJustification
                // as an 8th value with no matching header -- every column from "Company" onward
                // then silently shifted one column right of its own header (Company showing
                // Justification text, Proposed Document Number showing the Company name,
                // Proposed Version Number showing the Document Number, Division showing "1.0",
                // etc.) -- confirmed directly against a real exported .xlsx.
                var values = new List<string>
                {
                    row.DocumentType ?? "",
                    row.Id.ToString(),
                    row.Title ?? "",
                    row.DocumentJustification ?? "",
                    row.Company ?? "",
                    row.DocumentNumber ?? "",
                    row.ProposedVersionNumber ?? "1.0",
                };
                if (showDivision) values.Add(row.Division ?? "");
                if (showDepartment) values.Add(row.Department ?? "");
                if (showSubDepartment) values.Add(row.SubDepartment ?? "");
                if (showBusinessDomain) values.Add(row.BusinessDomain ?? "");
                values.AddRange(new[]
                {
                    FormatExportDate(row.CreatedAt),
                    row.RequestCreatedBy ?? "",
                    FormatExportDate(row.RequestCreatedAt),
                    row.PreviousVersionCreatedBy ?? "",
                    FormatExportDate(row.PreviousVersionCreatedOn),
                });

                for (int col = 0; col < values.Count; col++)
                {
                    worksheet.Cells[rowIndex, col + 1].Value = values[col];
                }
                rowIndex++;
            }

            worksheet.Cells[worksheet.Dimension.Address].AutoFitColumns(10, 60);

            return await package.GetAsByteArrayAsync();
        }
        catch (Exception ex)
        {
            // In a real application, you'd log this exception
            throw new CustomException("Failed to export data.", 500);
        }
    }

    // AllDocumentDto's date-like fields are already strings (the underlying SQL function casts
    // timestamps to text), in whatever raw format that cast produced -- reparses and reformats
    // them to "Aug, 02 2026 09:00:00" for the export. Non-date or unparseable values pass through
    // unchanged rather than being blanked out.
    private static string FormatExportDate(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt))
        {
            return dt.ToString("MMM, dd yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }

        return value ?? "";
    }




    public async Task<PaginationResult<EffectiveDocumentDetailsDto>> GetEffectiveDocumentsForRevisionAsync(GetDocumentDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            int CompanyId = int.Parse(_CompanyId);

            var whereClause = @"
                WHERE d.CompanyId = @CompanyId 
                  AND d.IsDeleted = FALSE 
                  AND d.IsActive = TRUE
                  -- The document's CURRENT state, not merely one it passed through.
                  --
                  -- This was an EXISTS over the whole state history, which asks whether
                  -- the document was EVER effective -- and an obsoleted document was. So a document
                  -- that had been formally retired was still offered for revision, and a user
                  -- could raise a revision against a withdrawn SOP. Same for a document already
                  -- superseded by a revision (REVISED).
                  --
                  -- Taking the latest transition is the idiom the draft list and My Documents
                  -- already use, so all three screens agree on what state a document is in.
                  AND (
                      SELECT ds.Code
                      FROM DocumentStateHistory dsh
                      JOIN DocumentStates ds ON ds.Id = dsh.ToStateId
                      WHERE dsh.DocumentId = d.Id
                      ORDER BY dsh.ChangedAt DESC, dsh.Id DESC LIMIT 1
                  ) IN ('EFFECTIVE', 'AUTHORIZED')

                  -- Not already under revision or obsoletion.
                  --
                  -- A revision now runs against the document itself and leaves it EFFECTIVE while
                  -- it is reviewed, which is correct -- it is still the controlled copy. But that
                  -- also means the state alone no longer says a change is in flight, so without
                  -- this a second revision could be raised against a document whose first one is
                  -- still with the approvers, and the two would write over each other on the same
                  -- draft version row.
                  AND NOT EXISTS (
                      SELECT 1 FROM WorkflowExecutions we
                      WHERE we.CompanyId = d.CompanyId
                        AND we.EntityType = 'Document'
                        AND we.EntityId = d.Id
                        AND we.Status = 'Running'
                  )";

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@"
                AND (
                    UPPER(d.Title) LIKE '%{search}%'
                    OR UPPER(d.DocumentNumber) LIKE '%{search}%'
                )";
            }

            // The screen's "Filter" dropdown, by review due date. Documents with no review date
            // set match neither option: "not scheduled for review" is not the same fact as "not
            // due yet", and filing them under either heading would report them as something they
            // are not. They remain visible when no filter is chosen.
            if (input.ReviewDateFilter == 1)
            {
                // Over Due -- the review date has already passed.
                whereClause += " AND d.NextReviewDate IS NOT NULL AND d.NextReviewDate < CURRENT_DATE";
            }
            else if (input.ReviewDateFilter == 2)
            {
                // Due within the next 30 days. Starts at today, so it never overlaps Over Due.
                whereClause += @" AND d.NextReviewDate IS NOT NULL
                                  AND d.NextReviewDate >= CURRENT_DATE
                                  AND d.NextReviewDate <= CURRENT_DATE + 30";
            }

            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "DOCUMENTNUMBER" => "d.DocumentNumber",
                "DOCUMENTNAME" => "d.Title",
                "TITLE" => "d.Title",
                "CREATEDAT" => "d.CreatedAt",
                "CREATEDBY" => "d.CreatedBy",
                "LASTMODIFIEDAT" => "d.LastModifiedAt",
                "LASTMODIFIEDBY" => "d.LastModifiedBy",
                _ => "d.Id"
            };

            string sortDirection = input.SortBy?.ToUpper() == "DESC" ? "DESC" : "ASC";
            int offset = (input.PageNumber - 1) * input.PageSize;

            var dataSql = $@"
                SELECT DISTINCT d.*,
                    prevver.CreatedAt AS PreviousVersionCreatedOn,
                    COALESCE(
                        NULLIF(LTRIM(RTRIM(COALESCE(prevemp.firstname, '') || ' ' || COALESCE(prevemp.midname, '') || ' ' || COALESCE(prevemp.lastname, ''))), ''),
                        prevver.CreatedBy
                    )::character varying AS PreviousVersionCreatedBy
                FROM Vw_Documents d
                -- The version before this one -- what this record supersedes. Same rule as every other
                -- grid that shows these two columns: order the document's versions by number and take
                -- the second, so it reads the same before and after the successor is authorised.
                -- Reverted attempts are skipped; one an approver sent back was never in force.
                LEFT JOIN LATERAL (
                    SELECT v.CreatedAt, v.CreatedBy
                    FROM DocumentVersions v
                    WHERE v.DocumentId = d.Id
                      AND v.CompanyId = d.CompanyId
                      AND COALESCE(v.IsDeleted, FALSE) = FALSE
                      AND COALESCE(v.ArchiveReason, '') <> 'Reverted'
                    ORDER BY
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 1)::int ELSE -1 END DESC,
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 2)::int ELSE -1 END DESC,
                        v.Id DESC
                    OFFSET 1 LIMIT 1
                ) prevver ON TRUE
                LEFT JOIN public.tblEmployee prevemp ON LTRIM(RTRIM(prevemp.empcode::text), '0') = LTRIM(RTRIM(prevver.CreatedBy::text), '0')
                INNER JOIN DocumentVersions dv ON dv.DocumentId = d.Id AND dv.CompanyId = d.CompanyId AND dv.VersionType = 2 
                {whereClause}
                ORDER BY {sortColumn} {sortDirection}
                OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            var countSql = $@"
                SELECT COUNT(DISTINCT d.Id)
                FROM Vw_Documents d
                INNER JOIN DocumentVersions dv ON dv.DocumentId = d.Id AND dv.CompanyId = d.CompanyId AND dv.VersionType = 2
                {whereClause};";

            var queryParams = new
            {
                CompanyId
            };

            return await HydrateEffectiveDocumentDetailsResultAsync(dataSql, countSql, queryParams, CompanyId);
        }
        catch (Exception ex)
        {
            throw ex;
        }
    }

    // Client requirement: a Revision or Obsoletion of an already-Effective document must only be
    // raised through DocumentRequestForm (which already supports it -- CreateAndSubmitRevisionDocumentRequestAsync),
    // go through that Request's own approval workflow, and only THEN be picked up here for the
    // user to complete and submit. Before this, Create/Update Document's Revision/Obsoletion grids
    // called GetEffectiveDocumentsForRevisionAsync directly -- the exact same "any Effective
    // document" list DocumentRequestForm uses to pick a target for a NEW request -- which let a
    // user revise/obsolete any Effective document straight from this screen with no Request or
    // approval step at all. This is the same "approved request, still Draft" case
    // GetRequestsPendingFinalizationAsync already covers for DRT-0001 (plain Creation), just
    // scoped to DRT-0002/DRT-0003 and returning the full document-detail shape (Version, Document
    // Type, Cabinet, content, distributions) the Revision/Obsoletion grids need -- that endpoint
    // only returns the bare id/number for a dropdown.
    public async Task<PaginationResult<EffectiveDocumentDetailsDto>> GetApprovedRevisionObsoletionRequestsAsync(GetDocumentDto input)
    {
        try
        {
            string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
            int CompanyId = int.Parse(_CompanyId);

            if (string.IsNullOrWhiteSpace(input.DocumentRequestTypeCode))
                throw new ArgumentException("DocumentRequestTypeCode is required", nameof(input.DocumentRequestTypeCode));

            var whereClause = @"
                WHERE dr.CompanyId = @CompanyId
                  AND dr.Status = 3 -- Approved
                  AND dr.DocumentId IS NOT NULL
                  AND dr.DocumentRequestTypeCode = @DocumentRequestTypeCode
                  -- One row per document: the LATEST approved request of this type. A document can
                  -- collect several approved requests (raised again, or raised while an earlier one
                  -- was still waiting to be actioned); listing them all showed identical-looking
                  -- rows and, depending on which was clicked, an older request's justification.
                  -- The most recent request is the one the person means.
                  AND dr.Id = (
                      SELECT MAX(x.Id) FROM DocumentRequests x
                      WHERE x.CompanyId = dr.CompanyId
                        AND x.DocumentId = dr.DocumentId
                        AND x.DocumentRequestTypeCode = dr.DocumentRequestTypeCode
                        AND x.Status = 3
                        AND COALESCE(x.IsDeleted, FALSE) = FALSE
                  )
                  -- Unlike a plain Creation request (GetRequestsPendingFinalizationAsync, which
                  -- can just check the document is still in Draft state), a Revision/Obsoletion
                  -- target document's own state is no help here: Revision moves it straight to
                  -- REVISED the moment the Request is approved (covering both ""not yet
                  -- resubmitted"" AND ""resubmitted, awaiting approval""), and Obsoletion never
                  -- changes the document's state at all until final approval. The only thing that
                  -- actually distinguishes ""not yet resubmitted"" is whether a Document-level
                  -- WorkflowExecution exists that started at/after this Request was linked
                  -- (CreateDocumentFromApprovedRequestAsync's own LastModifiedAt stamp) -- if one
                  -- does, the user already resubmitted and it belongs to their inbox/history now,
                  -- not this picker.
                  AND NOT EXISTS (
                      SELECT 1 FROM WorkflowExecutions we
                      WHERE we.CompanyId = dr.CompanyId
                        AND we.EntityType = 'Document'
                        AND we.EntityId = dr.DocumentId
                        AND we.StartedAt >= dr.LastModifiedAt
                  )";

            // The Document Type / cabinet filters on Create or Update Document. This query ignored
            // them, so picking a type left the grid listing every approved request.
            if (!string.IsNullOrWhiteSpace(input.DocumentTypeCode))
                whereClause += " AND d.DocumentTypeCode = @DocumentTypeCode";
            if (!string.IsNullOrWhiteSpace(input.DivisionCode))
                whereClause += " AND d.DivisionCode = @DivisionCode";
            if (!string.IsNullOrWhiteSpace(input.DepartmentCode))
                whereClause += " AND d.DepartmentCode = @DepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.SubDepartmentCode))
                whereClause += " AND d.SubDepartmentCode = @SubDepartmentCode";
            if (!string.IsNullOrWhiteSpace(input.BusinessDomainCode))
                whereClause += " AND d.BusinessDomainCode = @BusinessDomainCode";

            if (!string.IsNullOrWhiteSpace(input.SearchText))
            {
                var search = input.SearchText.Replace("'", "''").ToUpper();
                whereClause += $@"
                AND (
                    UPPER(d.Title) LIKE '%{search}%'
                    OR UPPER(d.DocumentNumber) LIKE '%{search}%'
                )";
            }

            if (input.ReviewDateFilter == 1)
            {
                whereClause += " AND d.NextReviewDate IS NOT NULL AND d.NextReviewDate < CURRENT_DATE";
            }
            else if (input.ReviewDateFilter == 2)
            {
                whereClause += @" AND d.NextReviewDate IS NOT NULL
                                  AND d.NextReviewDate >= CURRENT_DATE
                                  AND d.NextReviewDate <= CURRENT_DATE + 30";
            }

            string sortColumn = input.SortColumn?.ToUpper() switch
            {
                "DOCUMENTNUMBER" => "d.DocumentNumber",
                "DOCUMENTNAME" => "d.Title",
                "TITLE" => "d.Title",
                "CREATEDAT" => "d.CreatedAt",
                "CREATEDBY" => "d.CreatedBy",
                "LASTMODIFIEDAT" => "d.LastModifiedAt",
                "LASTMODIFIEDBY" => "d.LastModifiedBy",
                _ => "d.Id"
            };

            string sortDirection = input.SortBy?.ToUpper() == "DESC" ? "DESC" : "ASC";
            int offset = (input.PageNumber - 1) * input.PageSize;

            // Explicit column list (not d.*) so dr.Id can be aliased to RequestId without a
            // duplicate "requestid" column colliding with Vw_Documents' own -- that column holds
            // the ORIGINAL creation request, not the Revision/Obsoletion one this screen needs to
            // finalize.
            var dataSql = $@"
                SELECT
                    d.Id, d.CompanyId, d.DocumentNumber, dr.Id AS RequestId, d.DocumentTypeCode,
                    d.ParentDocumentId, d.Title, d.Justification, dr.Justification AS RequestJustification,
                    dr.RequestNumber, dr.CreatedAt AS RequestCreatedAt,
                    COALESCE(NULLIF(reqemp.FullName, ''), dr.CreatedBy)::character varying AS RequestCreatedByName,
                    d.DivisionCode, d.DepartmentCode,
                    d.SubDepartmentCode, d.BusinessDomainCode, d.NextReviewDate, d.IsActive, d.IsDeleted,
                    d.CreatedAt, d.CreatedBy, d.CreatedByName, d.LastModifiedByName, d.LastModifiedAt,
                    d.LastModifiedBy, d.DocumentURL,
                    -- Vw_Documents.Version/VersionContent resolve to whichever version the view
                    -- itself prefers -- the still-Effective one over a pending Draft, which is
                    -- correct for View Approved Documents but wrong here: this screen is about
                    -- to have the user finish and submit the Draft OpenRevisionDraftVersionAsync
                    -- already opened when the Request was approved, so it must show THAT version
                    -- number, not the one still in force. Reported live: My Approvals showed
                    -- Proposed Version Number 2.0/2.1 for this same request while this grid
                    -- showed 1.0 (document 254's own still-Effective version). Falls back to
                    -- Vw_Documents' own resolution for Obsoletion, which never opens a new Draft
                    -- version at all -- showing the current Effective version there is correct.
                    COALESCE(pendingdv.Version, d.Version) AS Version,
                    COALESCE(pendingdv.Content, d.VersionContent) AS VersionContent,
                    d.VersionType,
                    d.ChangeDescription, d.Company, d.Division, d.Department, d.BusinessDomain,
                    d.SubDepartment, d.DocumentType,
                    prevver.CreatedAt AS PreviousVersionCreatedOn,
                    COALESCE(
                        NULLIF(LTRIM(RTRIM(COALESCE(prevemp.firstname, '') || ' ' || COALESCE(prevemp.midname, '') || ' ' || COALESCE(prevemp.lastname, ''))), ''),
                        prevver.CreatedBy
                    )::character varying AS PreviousVersionCreatedBy
                FROM DocumentRequests dr
                INNER JOIN Vw_Documents d ON d.Id = dr.DocumentId AND d.CompanyId = dr.CompanyId
                -- Who raised the Request. LATERAL ... LIMIT 1 so an employee code present under more
                -- than one company can never multiply the rows.
                LEFT JOIN LATERAL (
                    SELECT LTRIM(RTRIM(COALESCE(re.firstname, '') || ' ' || COALESCE(re.midname, '') || ' ' || COALESCE(re.lastname, ''))) AS FullName
                    FROM public.tblEmployee re
                    WHERE LTRIM(RTRIM(re.empcode::text), '0') = LTRIM(RTRIM(dr.CreatedBy::text), '0')
                    ORDER BY (re.CompanyId = dr.CompanyId) DESC, re.empid DESC
                    LIMIT 1
                ) reqemp ON TRUE
                LEFT JOIN LATERAL (
                    SELECT v.Version, v.Content
                    FROM DocumentVersions v
                    WHERE v.DocumentId = d.Id
                      AND v.CompanyId = d.CompanyId
                      AND v.VersionType = 1
                      AND COALESCE(v.IsDeleted, FALSE) = FALSE
                    ORDER BY v.Id DESC
                    LIMIT 1
                ) pendingdv ON TRUE
                LEFT JOIN LATERAL (
                    SELECT v.CreatedAt, v.CreatedBy
                    FROM DocumentVersions v
                    WHERE v.DocumentId = d.Id
                      AND v.CompanyId = d.CompanyId
                      AND COALESCE(v.IsDeleted, FALSE) = FALSE
                      AND COALESCE(v.ArchiveReason, '') <> 'Reverted'
                    ORDER BY
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 1)::int ELSE -1 END DESC,
                        CASE WHEN v.Version ~ '^[0-9]+\.[0-9]+$'
                             THEN split_part(v.Version, '.', 2)::int ELSE -1 END DESC,
                        v.Id DESC
                    OFFSET 1 LIMIT 1
                ) prevver ON TRUE
                LEFT JOIN public.tblEmployee prevemp ON LTRIM(RTRIM(prevemp.empcode::text), '0') = LTRIM(RTRIM(prevver.CreatedBy::text), '0')
                {whereClause}
                ORDER BY {sortColumn} {sortDirection}
                OFFSET {offset} ROWS FETCH NEXT {input.PageSize} ROWS ONLY;";

            var countSql = $@"
                SELECT COUNT(DISTINCT d.Id)
                FROM DocumentRequests dr
                INNER JOIN Vw_Documents d ON d.Id = dr.DocumentId AND d.CompanyId = dr.CompanyId
                {whereClause};";

            var queryParams = new
            {
                CompanyId,
                DocumentRequestTypeCode = input.DocumentRequestTypeCode,
                input.DocumentTypeCode,
                input.DivisionCode,
                input.DepartmentCode,
                input.SubDepartmentCode,
                input.BusinessDomainCode
            };

            // This is the screen where the approved Revision request is finished and submitted, so it shows the list that
            // request proposed (kept apart from the document's own until the revision is approved) when there is one.
            return await HydrateEffectiveDocumentDetailsResultAsync(dataSql, countSql, queryParams, CompanyId, preferStagedRevisionList: true);
        }
        catch (Exception ex)
        {
            throw ex;
        }
    }

    // Shared by GetEffectiveDocumentsForRevisionAsync and GetApprovedRevisionObsoletionRequestsAsync
    // -- both build their own dataSql/countSql/queryParams (their WHERE/FROM genuinely differ),
    // then hand off here for the identical rest: run the two queries, map every row by hand into
    // EffectiveDocumentDetailsDto (Dapper's own typed materialization was never used for this --
    // see GetValue below), and hydrate each row's Distribution List / Document Users.
    private async Task<PaginationResult<EffectiveDocumentDetailsDto>> HydrateEffectiveDocumentDetailsResultAsync(
        string dataSql, string countSql, object queryParams, int CompanyId, bool preferStagedRevisionList = false)
    {
        try
        {
            var dynamicRequests = await _common.QueryAsync<dynamic>(dataSql, queryParams);
            var totalCount = await _common.ExecuteScalarAsync<int>(countSql, queryParams);


            var requests = new List<EffectiveDocumentDetailsDto>();
            foreach (var row in dynamicRequests)
            {
                var dict = row as IDictionary<string, object>;
                if (dict == null) continue;

                requests.Add(new EffectiveDocumentDetailsDto
                {
                    Id = GetValue<int>(dict, "id"),
                    DocumentNumber = GetValue<string>(dict, "documentnumber"),
                    CompanyId = GetValue<int>(dict, "companyid"),
                    Company = GetValue<string>(dict, "company"),
                    RequestId = GetValue<int>(dict, "requestid"),
                    Version = GetValue<string>(dict, "version"),
                    VersionType = GetValue<string>(dict, "versiontype"),
                    NextReviewDate = GetValue<string>(dict, "nextreviewdate"),
                    ParentDocumentId = GetValue<int>(dict, "parentdocumentid"),
                    DocumentId = GetValue<int>(dict, "documentid"),
                    RequestJustification = GetValue<string>(dict, "requestjustification"),
                    RequestNumber = GetValue<string>(dict, "requestnumber"),
                    RequestCreatedAt = GetValue<DateTime?>(dict, "requestcreatedat")?.ToString("yyyy-MM-dd HH:mm:ss"),
                    RequestCreatedByName = GetValue<string>(dict, "requestcreatedbyname"),
                    DocumentType = GetValue<string>(dict, "documenttype"),
                    DocumentTypeCode = GetValue<string>(dict, "documenttypecode"),
                    Division = GetValue<string>(dict, "division"),
                    DivisionCode = GetValue<string>(dict, "divisioncode"),
                    Department = GetValue<string>(dict, "department"),
                    DepartmentCode = GetValue<string>(dict, "departmentcode"),
                    SubDepartment = GetValue<string>(dict, "subdepartment"),
                    SubDepartmentCode = GetValue<string>(dict, "subdepartmentcode"),
                    BusinessDomain = GetValue<string>(dict, "businessdomain"),
                    BusinessDomainCode = GetValue<string>(dict, "businessdomaincode"),
                    DocumentName = GetValue<string>(dict, "title"),
                    DocumentURL = GetValue<string>(dict, "documenturl"),
                    // The document being revised carries its own saved content, and this row is
                    // where the Revision/Obsoletion screen reads it from to fill the rich text
                    // editor. The column is in the SELECT (Vw_Documents.versioncontent) and the
                    // property is on the DTO -- only this line was missing, so every revision
                    // opened with an empty editor even for a document with 7KB of saved content.
                    VersionContent = GetValue<string>(dict, "versioncontent"),
                    IsActive = GetValue<bool>(dict, "isactive"),
                    IsDeleted = GetValue<bool>(dict, "isdeleted"),
                    CreatedAt = GetValue<DateTime?>(dict, "createdat")?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty,
                    CreatedBy = GetValue<string>(dict, "createdby"),
                    LastModifiedAt = GetValue<DateTime?>(dict, "lastmodifiedat")?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty,
                    LastModifiedBy = GetValue<string>(dict, "lastmodifiedby"),
                    CreatedByName = GetValue<string>(dict, "createdbyname"),
                    LastModifiedByName = GetValue<string>(dict, "lastmodifiedbyname"),
                    // Copied across like everything else here -- this query reads rows as dynamic
                    // and builds the DTO by hand, so a column that is selected but not copied is
                    // dropped without trace.
                    PreviousVersionCreatedOn = GetValue<DateTime?>(dict, "previousversioncreatedon"),
                    PreviousVersionCreatedBy = GetValue<string>(dict, "previousversioncreatedby")
                });
            }

            if (!requests.Any())
                return new PaginationResult<EffectiveDocumentDetailsDto>
                {
                    Items = new List<EffectiveDocumentDetailsDto>(),
                    TotalCount = 0
                };


            //-------------------------------------------------
            // 2️⃣ Extract Ids
            //-------------------------------------------------

            var requestIds = requests.Select(x => x.Id).ToArray();

            //-------------------------------------------------
            // 3️⃣ Get Role Distributions
            //-------------------------------------------------

            // requestIds here are Document ids (Vw_Documents d's d.Id). Same fix as
            // GetDocumentByStatusAsync -- join the Document-scoped distribution tables (keyed by
            // DocumentId) instead of the Request-scoped ones (keyed by an unrelated
            // DocumentRequestId), which silently matched nothing for these ids. Aliased back to
            // DocumentRequestId/DistributionTypeId so the existing DTOs/mapping don't change.
            var roleDistributions = (await _common.QueryAsync<DistributionListReadDto>(@"
                SELECT dl.Id, dl.CompanyId, dl.DocumentId AS DocumentRequestId, dl.RoleId,
                       dl.DistributionType AS DistributionTypeId,
                       dl.DivisionCode, dl.DepartmentCode, dl.SubDepartmentCode, dl.BusinessDomainCode,
                       r.Name AS Role,
                       dl.IsRetrieved, dl.RetrievedAt,
                       -- RetrievedBy is an employee CODE (DocumentComponent.MarkDistributionRetrievedAsync
                       -- writes it from GetEmpCodeForHCMS, same as every other *By column in this
                       -- file) -- resolved to a display name here the same way CreatedBy/
                       -- LastModifiedBy already are everywhere else, instead of leaving the raw
                       -- code for the Distribution List grid/modal to show as-is.
                       COALESCE(
                           NULLIF(LTRIM(RTRIM(COALESCE(rbemp.firstname, '') || ' ' || COALESCE(rbemp.midname, '') || ' ' || COALESCE(rbemp.lastname, ''))), ''),
                           dl.RetrievedBy
                       ) AS RetrievedBy,
                       div.Name AS Division,
                       dep.Name AS Department,
                       subd.Name AS SubDepartment,
                       bd.Name AS BusinessDomain,
	                   dt.Name AS DistributionType
                   FROM " + (preferStagedRevisionList ? RoleDistributionsToShow : "DocumentRoleDistributions") + @" dl
                        LEFT JOIN tblsetupsdetail div ON div.sdlid::text = dl.DivisionCode AND div.smsid = 70
                        LEFT JOIN tblsetupsdetail dep ON dep.sdlid::text = dl.DepartmentCode AND dep.smsid = 84
                        LEFT JOIN tblsetupsdetail subd ON subd.sdlid::text = dl.SubDepartmentCode AND subd.smsid = 24
                        LEFT JOIN BusinessDomains bd ON dl.BusinessDomainCode = bd.Code
                        LEFT JOIN Companies c ON dl.CompanyId = c.Id
                        LEFT JOIN tblsetupsdetail r ON dl.RoleId = r.sdlid AND r.CompanyId = dl.CompanyId
		                LEFT JOIN DistributionTypes dt ON dl.DistributionType = dt.Id
                        LEFT JOIN public.tblEmployee rbemp ON LTRIM(RTRIM(rbemp.empcode::text), '0') = LTRIM(RTRIM(dl.RetrievedBy::text), '0')
                WHERE dl.CompanyId = @CompanyId
                AND dl.DocumentId = ANY(@RequestIds);",
                new
                {
                    CompanyId = CompanyId,
                    RequestIds = requestIds
                })).ToList();

            //-------------------------------------------------
            // 4️⃣ Get User Distributions
            //-------------------------------------------------

            var userDistributions = (await _common.QueryAsync<DocumentRequestUserDistribution>(@"
                SELECT drd.Id, drd.CompanyId, drd.DocumentId AS DocumentRequestId, drd.EmployeeCode,
                drd.RoleId, drd.DivisionCode, drd.DepartmentCode, drd.SubDepartmentCode, drd.BusinessDomainCode,
                LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' ||COALESCE(e.midname, '') || ' ' || COALESCE(e.lastname, ''))) AS EmployeeName,
                COALESCE(des.name, des_fallback.name) AS Designation, r.name AS Role
                FROM " + (preferStagedRevisionList ? UserDistributionsToShow : "DocumentUserDistributions") + @" drd
                LEFT JOIN tblEmployee e on LPAD(drd.EmployeeCode::text, 9, '0') = e.empCode  AND e.CompanyId = @CompanyId
                INNER JOIN TblEmpJobProfile ejp ON e.empid = ejp.empid AND COALESCE(ejp.active, TRUE) = TRUE  AND ejp.CompanyId = @CompanyId
                LEFT JOIN tblsetupsdetail des ON ejp.dsgid = des.sdlid  AND des.CompanyId = @CompanyId
                LEFT JOIN tblsetupsdetail des_fallback ON e.dsgid = des_fallback.sdlid  AND des_fallback.CompanyId = @CompanyId
                LEFT JOIN tblsetupsdetail r ON ejp.roleid = r.sdlid  AND r.CompanyId = @CompanyId
                WHERE drd.CompanyId = @CompanyId
                -- Only users picked in the Document Users grid are returned. Employees
                -- auto-expanded from the Distribution List carry a NULL RoleId, and DRUsersComponent
                -- skips those on purpose (it groups its rows by Role + Cabinet) -- so shipping them
                -- meant transferring thousands of rows per document that the screen then discarded.
                -- Measured on this data: one document sent 3,183 users and the grid used 1.
                AND drd.RoleId IS NOT NULL
                AND drd.DocumentId = ANY(@RequestIds);",
                new
                {
                    CompanyId = CompanyId,
                    RequestIds = requestIds
                })).ToList();

            //-------------------------------------------------
            // 5️⃣ Map Distributions Into Each Request
            //-------------------------------------------------

            // See DMSUtilities.CollapseAnyRoleGroups -- restores "Any role" for display when the
            // originating Request's picks were already expanded into concrete rows at submission.
            foreach (var request in requests)
            {
                var rawDistributionList = roleDistributions
                    .Where(x => x.DocumentRequestId == request.Id)
                    .Select(x => new DistributionListReadDto
                    {
                        Id = x.Id,
                        DocumentRequestId = x.DocumentRequestId,
                        CompanyId = x.CompanyId,
                        Company = x.Company,
                        RoleId = x.RoleId,
                        Role = x.Role,
                        DistributionTypeId = x.DistributionTypeId,
                        DistributionType = x.DistributionType,
                        Division = x.Division,
                        DivisionCode = x.DivisionCode,
                        Department = x.Department,
                        DepartmentCode = x.DepartmentCode,
                        SubDepartment = x.SubDepartment,
                        SubDepartmentCode = x.SubDepartmentCode,
                        BusinessDomain = x.BusinessDomain,
                        BusinessDomainCode = x.BusinessDomainCode,
                        IsRetrieved = x.IsRetrieved,
                        RetrievedAt = x.RetrievedAt,
                        RetrievedBy = x.RetrievedBy,
                    }).ToList();
                request.DistributionList = await RoleCabinetMappingQueries.CollapseAnyRoleGroupsAsync(_common, CompanyId, rawDistributionList);

                request.UserList = userDistributions
                    .Where(x => x.DocumentRequestId == request.Id)
                    .ToList();
            }

            return new PaginationResult<EffectiveDocumentDetailsDto>
            {
                Items = requests,
                TotalCount = totalCount
            };

        }
        catch (Exception ex)
        {
            throw ex;
        }
    }

    // Obsoletion distribution retrieval tracking (client requirement, Ayesha Naz): before an
    // Obsoletion can be submitted for approval, the user must confirm each Distribution List
    // entry's copy has actually been retrieved -- the physical copy collected, or the document
    // disabled digitally. Toggled from the Create/Update Document screen's Obsoletion tab; the
    // approver later reads the same IsRetrieved/RetrievedAt/RetrievedBy columns (via the
    // DistributionList already hydrated onto EffectiveDocumentDetailsDto) to verify it before
    // approving. DocumentRoleDistributions is "the Distribution List" -- see the migration
    // comment (db-changes-2026-09-30-obsoletion-retrieval.sql) for why this landed there and not
    // DocumentUserDistributions.
    // Returns who/when so the caller (DMSDocumentController.MarkDistributionRetrieved) can hand
    // it straight back to the browser. The click handler previously only had a bare success
    // boolean to go on, so it could flip the row's own "Retrieved" button green but had nothing
    // to put in the "Retrieved By" column -- it stayed blank until the whole grid was reloaded
    // from scratch (e.g. by reopening the document), which read as "nothing happened" on click.
    public async Task<(string? RetrievedByName, DateTime? RetrievedAt)> MarkDistributionRetrievedAsync(int distributionId, bool retrieved, IEnumerable<int>? alsoDistributionIds = null)
    {
        string _CompanyId = _utilities.GetCompanyId(_clientContextService.GetClientIP());
        int CompanyId = int.Parse(_CompanyId);
        var clientIp = _clientContextService.GetClientIP();
        var empId = _utilities.GetEmpid(clientIp);
        var empCode = _utilities.GetEmpCodeForHCMS(empId.ToString());

        // Physical: "retrieved" = the copy was collected. Digital: "retrieved" = the document was disabled for
        // the people the entry reaches, so their access is withdrawn -- and given back if it is undone.
        // One entry, or -- for the single "All" row that stands for a group of per-role rows -- every row of that group in one go.
        var ids = (alsoDistributionIds ?? Enumerable.Empty<int>()).Append(distributionId).Distinct().ToArray();

        var entry = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            SELECT d.DocumentId, (UPPER(COALESCE(dt.Name, '')) = 'DIGITAL') AS IsDigital
            FROM DocumentRoleDistributions d
            LEFT JOIN DistributionTypes dt ON dt.Id = d.DistributionType
            WHERE d.Id = @DistributionId AND d.CompanyId = @CompanyId;",
            new { DistributionId = distributionId, CompanyId });
        if (entry == null)
            throw new CustomException("Distribution entry not found.", 404);

        // Only rows of the same document as the entry clicked (the ids come from the browser).
        var row = await _common.QueryFirstOrDefaultAsync<dynamic>(@"
            UPDATE DocumentRoleDistributions
            SET IsRetrieved = @Retrieved,
                RetrievedAt = CASE WHEN @Retrieved THEN NOW() ELSE NULL END,
                RetrievedBy = CASE WHEN @Retrieved THEN @EmpCode ELSE NULL END
            WHERE Id = ANY(@DistributionIds) AND CompanyId = @CompanyId AND DocumentId = @DocumentId
            RETURNING
                (CASE WHEN @Retrieved THEN
                    (SELECT COALESCE(
                        NULLIF(LTRIM(RTRIM(COALESCE(e.firstname, '') || ' ' || COALESCE(e.midname, '') || ' ' || COALESCE(e.lastname, ''))), ''),
                        @EmpCode)
                     FROM tblEmployee e WHERE LTRIM(RTRIM(e.empcode::text), '0') = LTRIM(RTRIM(@EmpCode::text), '0'))
                 ELSE NULL END) AS RetrievedByName,
                RetrievedAt;",
            new { DistributionIds = ids, DocumentId = (int)entry.documentid, Retrieved = retrieved, EmpCode = empCode, CompanyId });

        if (entry.isdigital == true)
            await ApplyDigitalDisableAsync((int)entry.documentid, ids, CompanyId, retrieved, empCode);

        return (row?.retrievedbyname, row?.retrievedat);
    }

    // The people a Distribution List role entry reaches: active holders of that role within its cabinet scope --
    // the same rule InsertDocumentDistributionsAsync uses to expand a role into DocumentUserDistributions.
    private const string DistributionEntryUsersSql = @"
        FROM DocumentRoleDistributions dr
        INNER JOIN tblEmployee e ON e.CompanyId = dr.CompanyId AND COALESCE(e.Active, 1) IN (1, 2) AND e.CompanyId = @CompanyId
        INNER JOIN TblEmpJobProfile ejp ON e.empid = ejp.empid AND COALESCE(ejp.Active, TRUE) = TRUE AND ejp.CompanyId = @CompanyId
        LEFT JOIN DistributionTypes dt ON dt.Id = dr.DistributionType
        WHERE dr.DocumentId = @DocumentId
          AND dr.CompanyId = @CompanyId
          AND ejp.roleid = dr.RoleId
          AND (COALESCE(dr.DivisionCode, '') = '' OR dr.DivisionCode = e.divid::text)
          AND (COALESCE(dr.DepartmentCode, '') = '' OR dr.DepartmentCode = e.mdptid::text)
          AND (COALESCE(dr.SubDepartmentCode, '') = '' OR dr.SubDepartmentCode = e.dptid::text)
          AND 1 = 1";

    // Disabling a Digital entry removes the users it reached from the document's user list -- unless another entry
    // that is still in force (a Physical one, or a Digital one not disabled) reaches them too. Undoing it puts
    // them back. Only the users that came from expanding the Distribution List (RoleId NULL) are touched; anyone
    // picked by hand in Document Users keeps their row.
    private async Task ApplyDigitalDisableAsync(int documentId, int[] distributionIds, int companyId, bool disabled, string? empCode)
    {
        if (disabled)
        {
            await _common.ExecuteAsync(@"
                DELETE FROM DocumentUserDistributions u
                WHERE u.CompanyId = @CompanyId AND u.DocumentId = @DocumentId AND u.RoleId IS NULL
                  AND TRIM(u.EmployeeCode) IN (SELECT TRIM(e.empcode) " + DistributionEntryUsersSql + @" AND dr.Id = ANY(@DistributionIds))
                  AND TRIM(u.EmployeeCode) NOT IN (
                        SELECT TRIM(e.empcode) " + DistributionEntryUsersSql + @"
                           AND dr.Id <> ALL(@DistributionIds)
                           AND NOT (dr.IsRetrieved = TRUE AND UPPER(COALESCE(dt.Name, '')) = 'DIGITAL'));",
                new { CompanyId = companyId, DocumentId = documentId, DistributionIds = distributionIds });
        }
        else
        {
            await _common.ExecuteAsync(@"
                INSERT INTO DocumentUserDistributions (CompanyId, DocumentId, EmployeeCode, CreatedBy)
                SELECT DISTINCT dr.CompanyId, dr.DocumentId, TRIM(e.empcode), @CreatedBy " + DistributionEntryUsersSql + @"
                  AND dr.Id = ANY(@DistributionIds)
                  AND NOT EXISTS (
                      SELECT 1 FROM DocumentUserDistributions x
                      WHERE x.DocumentId = dr.DocumentId AND TRIM(x.EmployeeCode) = TRIM(e.empcode));",
                new { CompanyId = companyId, DocumentId = documentId, DistributionIds = distributionIds, CreatedBy = empCode });
        }
    }

    // Helper method to safely get values from the dynamic row
    private static T GetValue<T>(IDictionary<string, object> row, string columnName)
    {
        if (row.ContainsKey(columnName) && row[columnName] != null && row[columnName] != DBNull.Value)
        {
            try
            {
                var value = row[columnName];

                // Handle type conversions
                if (typeof(T) == typeof(int?) || typeof(T) == typeof(int))
                {
                    if (value is int intValue)
                        return (T)(object)intValue;
                    if (value is long longValue)
                        return (T)(object)(int)longValue;
                    if (value is decimal decimalValue)
                        return (T)(object)(int)decimalValue;
                }

                if (typeof(T) == typeof(string) && value != null)
                    return (T)(object)value.ToString();

                return (T)value;
            }
            catch
            {
                return default(T);
            }
        }
        return default(T);
    }


}

public class DocumentPreviewListsDto
{
    public List<DistributionListReadDto> DistributionList { get; set; } = new();
    public List<DocumentPreviewUserRoleDto> UserList { get; set; } = new();
}

public class DocumentPreviewUserRoleDto
{
    public string Division { get; set; } = "";
    public string Department { get; set; } = "";
    public string SubDepartment { get; set; } = "";
    public string Role { get; set; } = "";
    public int SelectedEmployees { get; set; }
}

public class ReapproveDocumentReviewDto
{
    public int DocumentId { get; set; }
    // Optional note kept with the review record.
    public string? Remarks { get; set; }
}

public class AuthorizeDocumentDto
{
    public int DocumentId { get; set; }
    public string Observation { get; set; }
    public string Action { get; set; } // "APPROVE" or "REJECT"
}

public class GetPendingAuthorization : TableFiltersDto
{
    public string? DocumentCategoryFilter { get; set; }
    public bool IsAuthorized { get; set; }
    public string? DivisionCode { get; set; }
    public string? DepartmentCode { get; set; }
    public string? SubDepartmentCode { get; set; }
    public string? BusinessDomainCode { get; set; }
    public string? DocumentTypeCode { get; set; }
    public string? ActionType { get; set; }
}

public class GetDocumentsPendingApprovalDto : TableFiltersDto
{
    public string? DivisionCode { get; set; }
    public string? DepartmentCode { get; set; }
    public string? SubDepartmentCode { get; set; }
    public string? BusinessDomainCode { get; set; }
    public string? DocumentTypeCode { get; set; }

}
public class GetAuthorizedDocumentsDto : TableFiltersDto
{
    public string? DivisionCode { get; set; }
    public string? DepartmentCode { get; set; }
    public string? SubDepartmentCode { get; set; }
    public string? BusinessDomainCode { get; set; }
    public string? DocumentTypeCode { get; set; }
}

public class GetDocumentsPendingTrainingDto : TableFiltersDto
{
    public string? DocumentCategoryFilter { get; set; }

    public string? DivisionCode { get; set; }
    public string? DepartmentCode { get; set; }
    public string? SubDepartmentCode { get; set; }
    public string? BusinessDomainCode { get; set; }
    public string? DocumentTypeCode { get; set; }
    public string? Requeststatus { get; set; }
}

public class DocumentsPendingTrainingCountsDto
{
    public int ClassroomCount { get; set; }
    public int OnlineCount { get; set; }
    public int TotalCount { get; set; }
}

public class GetApprovedDocumentsFilterDto : TableFiltersDto
{
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }

    /// <summary>
    /// Accepts "ApprovalDate" or "CreationDate"
    /// </summary>
    public string? DateFilterType { get; set; }

    public string? DivisionCode { get; set; }
    public string? DepartmentCode { get; set; }
    public string? SubDepartmentCode { get; set; }
    public string? BusinessDomainCode { get; set; }
    public string? DocumentTypeCode { get; set; }
    public string? ApprovedFromDate { get; set; }
    public string? ApprovedToDate { get; set; }
    public string? RequestCreatedFromDate { get; set; }
    public string? RequestCreatedToDate { get; set; }
    public string? RequestCreatedBy { get; set; }

    /// <summary>
    /// True for the Upload Old Documents screen's "Uploaded Documents" tab: only documents that
    /// came in through legacy upload / bulk import, not ones authored and approved in the system.
    /// Everything else (View Approved Documents) leaves it false and sees both.
    /// </summary>
    public bool ImportedOnly { get; set; }
}

public class PendingAuthorizationCountsDto
{
    public int PendingCount { get; set; }
    public int AuthorizedCount { get; set; }
    public int RejectedCount { get; set; }
}