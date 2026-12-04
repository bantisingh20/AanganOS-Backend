# CLAUDE.md — AanganOS-Backend

.NET 10 clean-architecture API + worker for AanganOS. SQL Server via EF Core 10. Solution: `App.slnx`.

## Projects (dependency direction →)

| Project | Role | References |
|---|---|---|
| `src/App.Domain` | Entities, enums, marker interfaces | — |
| `src/App.Contracts` | `ApiResult<T>`, `PagedData<T>`, `ErrorCodes`, JSON options | — |
| `src/App.Application` | `I*Service` interfaces, DTO records, exceptions, Querying, options, `CurrentUser` | Domain, Contracts |
| `src/App.Infrastructure` | `AppDbContext`, EF configs, ALL service implementations, `DependencyInjection.cs` | Application, Domain |
| `src/App.Api` | Controllers, middleware, auth, rate limiting, observability | Application, Infrastructure, Contracts |
| `src/App.Worker` | Background services (outbox, SLAs, preventive maintenance, AMC, walk-in expiry) | Application, Infrastructure |
| `tests/App.UnitTests`, `App.IntegrationTests`, `App.PropertyTests` | xUnit 2.9, EF Sqlite, FsCheck, WebApplicationFactory | |

No MediatR, FluentValidation, AutoMapper, Dapper, Serilog or repositories — services use `AppDbContext` directly.

## Commands

```powershell
dotnet build App.slnx
dotnet run --project src/App.Api          # http://localhost:5272 (Development)
dotnet run --project src/App.Worker
dotnet test App.slnx
dotnet run --project src/App.Api -- --migrate-only   # run pending schema sync + SQL scripts, then exit
docker compose up -d                      # local SQL Server 2022 only (no API container)
```

OpenAPI (`MapOpenApi`) and `/pipeline-demo/*` exist only in Development. Health: `/health/live`, `/health/ready`, `/health`.
Integration tests may fail: startup always runs `DatabaseMigrationRunner` (SQL Server `sp_getapplock`) and the demo endpoints are Development-only, while tests use SQLite + "Testing" env — verify before trusting them.

## Adding a feature (follow the Parcel module as the reference)

1. **Domain** `src/App.Domain/<Module>/X.cs` — inherit `TenantOwnedEntity` (per-community data) or `PlatformEntity` (global). Add `IUnitScoped` if residents should only see their own unit's rows. Statuses/categories are **string codes validated against master data**, not enums.
2. **EF config** `src/App.Infrastructure/Persistence/Configurations/<Module>Configurations.cs` (`IEntityTypeConfiguration<X>`, `ToTable`, max lengths, FKs `Restrict`, indexes `IX_<Entity>_<Cols>`) + `DbSet` in `AppDbContext`.
3. **Application** `src/App.Application/<Module>/IXService.cs` + `XDtos.cs` — positional `sealed record`s: `XDto` (read), `XRequest` (input).
4. **Infrastructure** `src/App.Infrastructure/<Module>/XService.cs` — `sealed` class, primary constructor. Typical flow: `IAuthorizationGuard` check → validate codes (`MasterDataKeys`) → build entity → `db.X.Add` → `audit.AppendAsync` → `notifications.EnqueueAsync` → **one** `SaveChangesAsync` → map to DTO.
5. **Register** `services.AddScoped<IXService, XService>()` in `src/App.Infrastructure/DependencyInjection.cs`.
6. **Controller** `src/App.Api/Controllers/XController.cs` — `[ApiController]`, primary-ctor injection, full route strings `api/v1/...`, `{id:guid}` constraints, nested `*Body` request classes with DataAnnotations mapped to `*Request` records, return `Ok(ApiResult<T>.Ok(dto, string.Empty))`. Writes get `[EnableRateLimiting(RateLimitingExtensions.WritePolicy)]`. Every protected action gets `[RequirePermission(PermissionAction.X, "EntityName")]`. Deletes return `DeletedResponse(id)`.
7. **SQL script** for the permission rows + role grants (and menus/seed/config) — see below.
8. Update `docs/PERMISSIONS.md` matrix for new endpoints.

Note namespace quirk: the Configuration folders use `App.*.Config` namespaces.

## Errors

Throw from services (messages are shown to clients): `ValidationException(field, reason)`, `NotFoundException`, `ForbiddenException`, `UnauthenticatedException`, `ConflictException`, `IntegrationFailureException`, `SubscriptionExpiredException` (`src/App.Application/Exceptions/`).
`ExceptionHandlingMiddleware` maps them to the envelope (codes in `App.Contracts/Errors/ErrorCodes.cs`); unknown → 500 `INTERNAL_ERROR`. Every handled error (incl. 4xx) is written to the `ErrorLogs` table with sensitive fields redacted. Concurrency conflicts (`RowVersion`) become `ConflictException`.

## Multi-tenancy & data rules

- Tenant = **Community**. Identity/scope comes only from JWT claims via injected `CurrentUser` (`Application/Abstractions/Security/CurrentUser.cs`): `CommunityId`, `OrganizationId`, `UnitId`, `IsSuperAdmin`, `IsResident`, `AccessibleCommunityIds`.
- `AppDbContext` global filters: soft-delete + community scoping + resident unit scoping. Use `IgnoreQueryFilters()` only deliberately (workers, cross-tenant admin ops). Workers run as `CurrentUser.System`.
- `AuditSaveChangesInterceptor` stamps Created/Updated fields and converts `Remove()` into soft delete. `AuditLog`, `CustodyTimelineEntry`, `EquipmentHistoryEntry` are append-only — never update/delete.
- Inside services, call `IAuthorizationGuard.EnsureCommunityAuthorized(communityId)` for explicit community IDs from requests.
- Config values: `IConfigService.Get*Async(key, default, communityId)` (community override → platform). Keys in `ConfigKeys` / `MasterDataKeys`. Don't hardcode lists or thresholds.
- Notifications: `INotificationService.EnqueueAsync` only adds an outbox row — the caller's `SaveChangesAsync` commits it. Email/SMS via `IMessageSender` (outbox). Template keys in `NotificationKeys`.
- Idempotent writes (payments, parcel handover): `IIdempotencyService.ExecuteAsync` with the `Idempotency-Key` header.
- Files: `IFileService` → local blob store (`FileStorage:RootPath`), served only via authenticated `GET /api/v1/files/{reference}`.

## List endpoints (paging/sort/filter)

Use `src/App.Application/Querying`: a static `ListQueryConfiguration<T>` per service (`.Sortable/.Filterable/.Searchable/.WithDefaultSort`) and `query.ToPagedResultAsync(params, config, projection, pageSizePolicy, executor, ct)`. Controllers accept `search`, `sort=field:desc` (`EndpointSort.Parse`), `page`, `pageSize`, typed filters → `FilterTerm`. Fields not in the allow-list are rejected with `VALIDATION_ERROR`. Page size clamped by `ConfigPageSizePolicy` (default 50, max 200).

## Database schema & SQL scripts (no EF migrations!)

On startup: `EnsureCreated` → `DatabaseMigrationRunner.AutoSyncSchemaAsync` (creates missing tables/columns/indexes from the EF model; **columns always added as NULL; never alters or drops**) → runs `scripts/sql/*.sql` in filename order, tracked in `dbo.__DatabaseMigrations`, each in a transaction, split on `GO`.

- New script name: `NNNNNNNN_snake_description.sql`, 8-digit zero-padded, next number after the highest existing (`00000012` at time of writing → `00000013`). Header comment block describing purpose + rollback.
- Scripts **must be idempotent** (`IF NOT EXISTS`, `IF COL_LENGTH(...) IS NULL`, `MERGE`). Never edit a script that has already run anywhere — add a new one.
- Use scripts for: non-null columns / defaults, backfills, renames, seed data, menus, config keys, permissions & grants.
- New permission pattern (copy `00000008_endpoint_permission_grants.sql`): insert `Permissions(ResourceType=<exact entity name>, Action)`, grant to global system roles (`CommunityId IS NULL`), `CreatedBy='migration-NNNNNNNN'`.
- `00000000_master_init.sql` is seed data only. `sp_DeleteOrganizationCascade.sql` hard-deletes an org; it runs once as a migration — edits won't re-run.

## RBAC

- `[RequirePermission]` → `PermissionAuthorizationMiddleware` → `AuthorizationService` (`Users.RoleId → RolePermissions → Permissions`). Actions: View 0, Create 1, Edit 2, Delete 3, Approve 4, Export 5, Assign 6, Access 7. Superadmin bypasses.
- `Security:EnforcePermissions`: true = 403; false = audit-only (logs `[RBAC audit] would deny`); unset = enforced except Development. Development appsettings sets **false** — a missing grant won't show up locally; check the logs.
- Menu visibility (`MenuService`) uses **exact** resource:action matching on `MenuItems.RequiredPermissionResource/Actions`; `Surface` App=0, Admin=1, Common=2.
- Full matrix, holes and follow-ups: `docs/PERMISSIONS.md`.

## Style

- C# file-scoped namespaces, nullable on, primary constructors, `sealed` classes/records, async all the way with `CancellationToken`.
- Comments cite requirement/task numbers (e.g. `// Req 28.1`) — keep that style when touching related code.
- Rate limiting: auth endpoints use the `auth` policy; writes the `write` policy.
- Never log secrets; logging goes through `RedactingLoggerProvider` (`Observability:SensitiveKeys`).
