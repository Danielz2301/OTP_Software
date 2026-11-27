using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Thread-safe 15-day rolling SQLite WAL history store for OTP unit records and <c>UnLoad_1.log</c> enrichment runs.
/// </summary>
public sealed class SqliteHistoryStore : IHistoryStore
{
    public const int DefaultRetentionDays = 15;
    private const int PurgeChunkSize = 5000;
    private const int IncrementalVacuumPages = 200;
    private const int SqliteCorruptErrorCode = 11;
    private const int SqliteNotADbErrorCode = 26;
    private static readonly TimeSpan UnloadBoundaryMargin = TimeSpan.FromMinutes(2);

    private const string SchemaVersionKey = "schema_version";
    private const string SchemaVersionValue = "2";
    private const string LastPurgedDateKey = "last_purged_date";

    private const string UnloadSelectColumns =
        "machine, panel_name, timestamp_ticks, otp_total_time_ms, aoi_result, aoi_defect_code, " +
        "aoi_defect_grade, aoi_workstation, aoi_takt_time, aoi_abnormal_kind, camera_log_path, " +
        "otp_defect_code, otp_defect_value, test_result, roi_location, defect_codes, " +
        "mes_result, mes_transaction_time, source_file, aoi_defects_json";

    private const string SyncCheckpointSelectColumns =
        "machine, stream_kind, active_path, byte_offset, file_length, creation_utc_ticks, " +
        "head_sample_len, head_fingerprint, first_line_fingerprint, tail_sample_len, " +
        "tail_fingerprint, max_timestamp_ticks, updated_utc_ticks";

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly int _retentionDays;
    private readonly TimeProvider _timeProvider;
    private readonly Action<string>? _diagnosticLogger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private bool _initialized;
    private long _dbGeneration;
    private int _disposed;
    private int _disposeGateOnRelease;

    static SqliteHistoryStore()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    public SqliteHistoryStore(
        string databasePath,
        int retentionDays = DefaultRetentionDays,
        TimeProvider? timeProvider = null,
        Action<string>? diagnosticLogger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        _databasePath = Path.GetFullPath(databasePath.Trim());
        _retentionDays = Math.Clamp(retentionDays, 1, DefaultRetentionDays);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _diagnosticLogger = diagnosticLogger;

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true
        }.ToString();
    }

    /// <summary>
    /// Resolves the local SQLite database file path under <paramref name="appRootDir"/>,
    /// redirecting to <c>%LOCALAPPDATA%\OTPSoftware\data\otp-history.db</c> when the application root
    /// resides on a UNC share or mapped network drive.
    /// </summary>
    public static string ResolveDatabasePath(string appRootDir, out bool redirectedToLocalAppData)
    {
        if (string.IsNullOrWhiteSpace(appRootDir))
        {
            redirectedToLocalAppData = true;
            return GetLocalAppDataDatabasePath();
        }

        string trimmed = appRootDir.Trim();
        if (SecurityPathValidator.IsUncLikePath(trimmed))
        {
            redirectedToLocalAppData = true;
            return GetLocalAppDataDatabasePath();
        }

        string fullAppRoot;
        try
        {
            fullAppRoot = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            redirectedToLocalAppData = true;
            return GetLocalAppDataDatabasePath();
        }

        string? pathRoot = Path.GetPathRoot(fullAppRoot);
        if (string.IsNullOrWhiteSpace(pathRoot) || SecurityPathValidator.IsUncLikePath(pathRoot))
        {
            redirectedToLocalAppData = true;
            return GetLocalAppDataDatabasePath();
        }

        if (IsNetworkDriveRoot(pathRoot))
        {
            redirectedToLocalAppData = true;
            return GetLocalAppDataDatabasePath();
        }

        redirectedToLocalAppData = false;
        return Path.Combine(fullAppRoot, "data", "otp-history.db");
    }

    public async Task UpsertUnitsAsync(IReadOnlyList<UnitRecord> units, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (units is null || units.Count == 0)
            return;

        long cutoffTicks = ComputeCutoffLocal(_timeProvider.GetLocalNow().DateTime).Ticks;
        if (!HasAnyEligibleUnit(units, cutoffTicks))
            return;

        await ExecuteWriteWithRecoveryAsync(async token =>
        {
            // Recompute cutoff inside write gate in case time advanced while waiting, keeping stale filter strict.
            long effectiveCutoffTicks = ComputeCutoffLocal(_timeProvider.GetLocalNow().DateTime).Ticks;
            if (!HasAnyEligibleUnit(units, effectiveCutoffTicks))
                return 0;

            using var conn = await OpenConfiguredConnectionAsync(token).ConfigureAwait(false);
            using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO units (source, timestamp_ticks, pmnt, panel_name, blu_name, errors_text, is_ng, mes_result)
                VALUES (@source, @ts, @pmnt, @panel, @blu, @errors, @is_ng, @mes)
                ON CONFLICT(source, timestamp_ticks, panel_name, pmnt) DO UPDATE SET
                    blu_name = CASE WHEN excluded.blu_name <> '' THEN excluded.blu_name ELSE units.blu_name END,
                    errors_text = CASE WHEN excluded.errors_text <> '' THEN excluded.errors_text ELSE units.errors_text END,
                    is_ng = MAX(units.is_ng, excluded.is_ng),
                    mes_result = CASE WHEN excluded.mes_result <> '' THEN excluded.mes_result ELSE units.mes_result END;
                """;

            var pSource = cmd.Parameters.Add("@source", SqliteType.Text);
            var pTs = cmd.Parameters.Add("@ts", SqliteType.Integer);
            var pPmnt = cmd.Parameters.Add("@pmnt", SqliteType.Text);
            var pPanel = cmd.Parameters.Add("@panel", SqliteType.Text);
            var pBlu = cmd.Parameters.Add("@blu", SqliteType.Text);
            var pErrors = cmd.Parameters.Add("@errors", SqliteType.Text);
            var pIsNg = cmd.Parameters.Add("@is_ng", SqliteType.Integer);
            var pMes = cmd.Parameters.Add("@mes", SqliteType.Text);
            await cmd.PrepareAsync(token).ConfigureAwait(false);

            foreach (var unit in units)
            {
                token.ThrowIfCancellationRequested();
                if (unit?.Timestamp is not { } ts || ts.Ticks < effectiveCutoffTicks)
                    continue;

                string errorsText = FormatErrors(unit.Errors);
                int isNg = errorsText.Length > 0 || unit.IsNg ? 1 : 0;

                pSource.Value = (unit.Source ?? string.Empty).Trim();
                pTs.Value = ts.Ticks;
                pPmnt.Value = unit.Pmnt ?? string.Empty;
                pPanel.Value = unit.PanelName ?? string.Empty;
                pBlu.Value = unit.BluName ?? string.Empty;
                pErrors.Value = errorsText;
                pIsNg.Value = isNg;
                pMes.Value = unit.MesResult ?? string.Empty;

                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            await tx.CommitAsync(token).ConfigureAwait(false);
            return 0;
        }, ct).ConfigureAwait(false);
    }

    public async Task UpsertUnloadRunsAsync(IReadOnlyList<UnloadRecordInfo> runs, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (runs is null || runs.Count == 0)
            return;

        long cutoffTicks = ComputeCutoffLocal(_timeProvider.GetLocalNow().DateTime).Ticks;
        if (!HasAnyEligibleUnloadRun(runs, cutoffTicks))
            return;

        await ExecuteWriteWithRecoveryAsync(async token =>
        {
            long effectiveCutoffTicks = ComputeCutoffLocal(_timeProvider.GetLocalNow().DateTime).Ticks;
            if (!HasAnyEligibleUnloadRun(runs, effectiveCutoffTicks))
                return 0;

            using var conn = await OpenConfiguredConnectionAsync(token).ConfigureAwait(false);
            using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO unload_runs (
                    machine, panel_name, timestamp_ticks,
                    otp_total_time_ms, aoi_result, aoi_defect_code, aoi_defect_grade, aoi_workstation,
                    aoi_takt_time, aoi_abnormal_kind, camera_log_path, otp_defect_code, otp_defect_value,
                    test_result, roi_location, defect_codes, mes_result, mes_transaction_time,
                    source_file, aoi_defects_json)
                VALUES (
                    @machine, @panel, @ts,
                    @otp_ms, @aoi_res, @aoi_code, @aoi_grade, @aoi_ws,
                    @aoi_tt, @aoi_abn, @cam_path, @otp_code, @otp_val,
                    @test_res, @roi_loc, @def_codes, @mes_res, @mes_time,
                    @src_file, @aoi_json)
                ON CONFLICT(machine, panel_name, timestamp_ticks) DO UPDATE SET
                    otp_total_time_ms = COALESCE(excluded.otp_total_time_ms, unload_runs.otp_total_time_ms),
                    aoi_result = CASE WHEN excluded.aoi_result <> '' THEN excluded.aoi_result ELSE unload_runs.aoi_result END,
                    aoi_defect_code = CASE WHEN excluded.aoi_defect_code <> '' THEN excluded.aoi_defect_code ELSE unload_runs.aoi_defect_code END,
                    aoi_defect_grade = CASE WHEN excluded.aoi_defect_grade <> '' THEN excluded.aoi_defect_grade ELSE unload_runs.aoi_defect_grade END,
                    aoi_workstation = CASE WHEN excluded.aoi_workstation <> '' THEN excluded.aoi_workstation ELSE unload_runs.aoi_workstation END,
                    aoi_takt_time = COALESCE(excluded.aoi_takt_time, unload_runs.aoi_takt_time),
                    aoi_abnormal_kind = CASE WHEN excluded.aoi_abnormal_kind <> 0 THEN excluded.aoi_abnormal_kind ELSE unload_runs.aoi_abnormal_kind END,
                    camera_log_path = CASE WHEN excluded.camera_log_path <> '' THEN excluded.camera_log_path ELSE unload_runs.camera_log_path END,
                    otp_defect_code = CASE WHEN excluded.otp_defect_code <> '' THEN excluded.otp_defect_code ELSE unload_runs.otp_defect_code END,
                    otp_defect_value = CASE WHEN excluded.otp_defect_value <> '' THEN excluded.otp_defect_value ELSE unload_runs.otp_defect_value END,
                    test_result = CASE WHEN excluded.test_result <> '' THEN excluded.test_result ELSE unload_runs.test_result END,
                    roi_location = CASE WHEN excluded.roi_location <> '' THEN excluded.roi_location ELSE unload_runs.roi_location END,
                    defect_codes = CASE WHEN excluded.defect_codes <> '' THEN excluded.defect_codes ELSE unload_runs.defect_codes END,
                    mes_result = CASE WHEN excluded.mes_result <> '' THEN excluded.mes_result ELSE unload_runs.mes_result END,
                    mes_transaction_time = CASE WHEN excluded.mes_transaction_time <> '' THEN excluded.mes_transaction_time ELSE unload_runs.mes_transaction_time END,
                    source_file = CASE WHEN excluded.source_file <> '' THEN excluded.source_file ELSE unload_runs.source_file END,
                    aoi_defects_json = COALESCE(excluded.aoi_defects_json, unload_runs.aoi_defects_json);
                """;

            var pMachine = cmd.Parameters.Add("@machine", SqliteType.Text);
            var pPanel = cmd.Parameters.Add("@panel", SqliteType.Text);
            var pTs = cmd.Parameters.Add("@ts", SqliteType.Integer);
            var pOtpMs = cmd.Parameters.Add("@otp_ms", SqliteType.Real);
            var pAoiRes = cmd.Parameters.Add("@aoi_res", SqliteType.Text);
            var pAoiCode = cmd.Parameters.Add("@aoi_code", SqliteType.Text);
            var pAoiGrade = cmd.Parameters.Add("@aoi_grade", SqliteType.Text);
            var pAoiWs = cmd.Parameters.Add("@aoi_ws", SqliteType.Text);
            var pAoiTt = cmd.Parameters.Add("@aoi_tt", SqliteType.Real);
            var pAoiAbn = cmd.Parameters.Add("@aoi_abn", SqliteType.Integer);
            var pCamPath = cmd.Parameters.Add("@cam_path", SqliteType.Text);
            var pOtpCode = cmd.Parameters.Add("@otp_code", SqliteType.Text);
            var pOtpVal = cmd.Parameters.Add("@otp_val", SqliteType.Text);
            var pTestRes = cmd.Parameters.Add("@test_res", SqliteType.Text);
            var pRoiLoc = cmd.Parameters.Add("@roi_loc", SqliteType.Text);
            var pDefCodes = cmd.Parameters.Add("@def_codes", SqliteType.Text);
            var pMesRes = cmd.Parameters.Add("@mes_res", SqliteType.Text);
            var pMesTime = cmd.Parameters.Add("@mes_time", SqliteType.Text);
            var pSrcFile = cmd.Parameters.Add("@src_file", SqliteType.Text);
            var pAoiJson = cmd.Parameters.Add("@aoi_json", SqliteType.Text);
            await cmd.PrepareAsync(token).ConfigureAwait(false);

            foreach (var run in runs)
            {
                token.ThrowIfCancellationRequested();
                if (run?.Timestamp is not { } ts || ts.Ticks < effectiveCutoffTicks)
                    continue;

                pMachine.Value = (run.Machine ?? string.Empty).Trim();
                pPanel.Value = (run.PanelName ?? string.Empty).Trim();
                pTs.Value = ts.Ticks;
                pOtpMs.Value = run.OtpTotalTimeMs.HasValue ? run.OtpTotalTimeMs.Value : DBNull.Value;
                pAoiRes.Value = run.AoiResult ?? string.Empty;
                pAoiCode.Value = run.AoiDefectCode ?? string.Empty;
                pAoiGrade.Value = run.AoiDefectGrade ?? string.Empty;
                pAoiWs.Value = run.AoiWorkStation ?? string.Empty;
                pAoiTt.Value = run.AoiTaktTime.HasValue ? run.AoiTaktTime.Value : DBNull.Value;
                pAoiAbn.Value = (int)run.AoiAbnormalKind;
                pCamPath.Value = run.CameraLogPath ?? string.Empty;
                pOtpCode.Value = run.OtpDefectCode ?? string.Empty;
                pOtpVal.Value = run.OtpDefectValue ?? string.Empty;
                pTestRes.Value = run.TestResult ?? string.Empty;
                pRoiLoc.Value = run.RoiLocation ?? string.Empty;
                pDefCodes.Value = run.DefectCodes ?? string.Empty;
                pMesRes.Value = run.MesResult ?? string.Empty;
                pMesTime.Value = run.MesTransactionTime ?? string.Empty;
                pSrcFile.Value = run.SourceFile ?? string.Empty;
                pAoiJson.Value = SerializeAoiDefectsOrNull(run.AoiDefects);

                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            await tx.CommitAsync(token).ConfigureAwait(false);
            return 0;
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UnitRecord>> QueryUnitsAsync(
        IReadOnlyList<string>? machines,
        DateTime? startTime,
        DateTime? endTime,
        int maxRows = 0,
        CancellationToken ct = default)
    {
        var (hasMachineFilter, normalizedMachines) = NormalizeMachines(machines);
        if (hasMachineFilter && normalizedMachines.Length == 0)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();
            return [];
        }

        return await ExecuteReadWithRecoveryAsync(async token =>
        {
            using var conn = await OpenConfiguredConnectionAsync(token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();

            var sql = new StringBuilder(
                "SELECT source, timestamp_ticks, pmnt, panel_name, blu_name, errors_text, mes_result FROM units");

            AppendMachineAndTimeWhereClause(
                sql,
                cmd,
                machineColumn: "source",
                hasMachineFilter: hasMachineFilter,
                machines: normalizedMachines,
                startTicks: startTime?.Ticks,
                endTicks: endTime?.Ticks);

            if (maxRows > 0)
            {
                sql.Append(" ORDER BY timestamp_ticks DESC, id DESC LIMIT @maxRows");
                cmd.Parameters.Add("@maxRows", SqliteType.Integer).Value = maxRows;
            }
            else
            {
                sql.Append(" ORDER BY timestamp_ticks ASC, id ASC");
            }

            cmd.CommandText = sql.ToString();

            var results = new List<UnitRecord>();
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                string errorsText = reader.GetString(5);
                IReadOnlyList<string> errors = string.IsNullOrEmpty(errorsText)
                    ? []
                    : errorsText.Split('|', StringSplitOptions.RemoveEmptyEntries);

                results.Add(new UnitRecord
                {
                    Source = reader.GetString(0),
                    Timestamp = new DateTime(reader.GetInt64(1)),
                    Pmnt = reader.GetString(2),
                    PanelName = reader.GetString(3),
                    BluName = reader.GetString(4),
                    Errors = errors,
                    MesResult = reader.GetString(6)
                });
            }

            if (maxRows > 0 && results.Count > 1)
            {
                results.Reverse();
            }

            return (IReadOnlyList<UnitRecord>)results;
        }, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsAsync(
        IReadOnlyList<string>? machines,
        DateTime? startTime,
        DateTime? endTime,
        CancellationToken ct = default) =>
        QueryUnloadRunsAsync(machines, startTime, endTime, maxRows: 0, ct);

    public async Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsAsync(
        IReadOnlyList<string>? machines,
        DateTime? startTime,
        DateTime? endTime,
        int maxRows,
        CancellationToken ct = default)
    {
        var (hasMachineFilter, normalizedMachines) = NormalizeMachines(machines);
        if (hasMachineFilter && normalizedMachines.Length == 0)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();
            return [];
        }

        long? startTicks = startTime.HasValue ? SubtractBoundaryMarginClamped(startTime.Value.Ticks) : null;
        long? endTicks = endTime.HasValue ? AddBoundaryMarginClamped(endTime.Value.Ticks) : null;

        return await ExecuteReadWithRecoveryAsync(async token =>
        {
            using var conn = await OpenConfiguredConnectionAsync(token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();

            var sql = new StringBuilder("SELECT ");
            sql.Append(UnloadSelectColumns);
            sql.Append(" FROM unload_runs");

            AppendMachineAndTimeWhereClause(
                sql,
                cmd,
                machineColumn: "machine",
                hasMachineFilter: hasMachineFilter,
                machines: normalizedMachines,
                startTicks: startTicks,
                endTicks: endTicks);

            if (maxRows > 0)
            {
                sql.Append(" ORDER BY timestamp_ticks DESC, id DESC LIMIT @maxRows");
                cmd.Parameters.Add("@maxRows", SqliteType.Integer).Value = maxRows;
            }
            else
            {
                sql.Append(" ORDER BY timestamp_ticks ASC, id ASC");
            }

            cmd.CommandText = sql.ToString();

            var results = new List<UnloadRecordInfo>();
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(ReadUnloadRecordInfo(reader));
            }

            if (maxRows > 0 && results.Count > 1)
            {
                results.Reverse();
            }

            return (IReadOnlyList<UnloadRecordInfo>)results;
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UnloadRecordInfo>> QueryUnloadRunsByPanelAsync(
        string? machine,
        string panelName,
        int maxRuns = 20,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(panelName) || maxRuns <= 0)
            return [];

        string trimmedPanel = panelName.Trim();
        string? trimmedMachine = string.IsNullOrWhiteSpace(machine) ? null : machine.Trim();

        return await ExecuteReadWithRecoveryAsync(async token =>
        {
            using var conn = await OpenConfiguredConnectionAsync(token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();

            if (trimmedMachine is not null)
            {
                cmd.CommandText = $"""
                    SELECT {UnloadSelectColumns}
                    FROM unload_runs
                    WHERE machine = @machine COLLATE NOCASE
                      AND panel_name = @panelName COLLATE NOCASE
                    ORDER BY timestamp_ticks DESC, id DESC
                    LIMIT @maxRuns;
                    """;
                cmd.Parameters.Add("@machine", SqliteType.Text).Value = trimmedMachine;
            }
            else
            {
                cmd.CommandText = $"""
                    SELECT {UnloadSelectColumns}
                    FROM unload_runs
                    WHERE panel_name = @panelName COLLATE NOCASE
                    ORDER BY timestamp_ticks DESC, id DESC
                    LIMIT @maxRuns;
                    """;
            }

            cmd.Parameters.Add("@panelName", SqliteType.Text).Value = trimmedPanel;
            cmd.Parameters.Add("@maxRuns", SqliteType.Integer).Value = maxRuns;

            var results = new List<UnloadRecordInfo>();
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(ReadUnloadRecordInfo(reader));
            }

            return (IReadOnlyList<UnloadRecordInfo>)results;
        }, ct).ConfigureAwait(false);
    }

    public async Task<HistoryPurgeResult> PurgeExpiredAsync(DateTime? asOfLocal = null, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        return await ExecuteWriteWithRecoveryAsync(async token =>
        {
            DateTime referenceLocal = asOfLocal ?? _timeProvider.GetLocalNow().DateTime;
            DateTime cutoffLocal = ComputeCutoffLocal(referenceLocal);
            long cutoffTicks = cutoffLocal.Ticks;
            string purgedDateText = referenceLocal.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            using var conn = await OpenConfiguredConnectionAsync(token).ConfigureAwait(false);

            int deletedUnits = await ExecuteBatchDeleteAsync(conn, "units", cutoffTicks, token).ConfigureAwait(false);
            int deletedUnloadRuns = await ExecuteBatchDeleteAsync(conn, "unload_runs", cutoffTicks, token).ConfigureAwait(false);

            using (var metaCmd = conn.CreateCommand())
            {
                metaCmd.CommandText = """
                    INSERT INTO schema_meta (key, value)
                    VALUES (@key, @value)
                    ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                    """;
                metaCmd.Parameters.Add("@key", SqliteType.Text).Value = LastPurgedDateKey;
                metaCmd.Parameters.Add("@value", SqliteType.Text).Value = purgedDateText;
                await metaCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            if (deletedUnits > 0 || deletedUnloadRuns > 0)
            {
                await ExecuteNonQueryAsync(
                    conn,
                    $"PRAGMA incremental_vacuum({IncrementalVacuumPages}); PRAGMA wal_checkpoint(PASSIVE);",
                    token).ConfigureAwait(false);

                _diagnosticLogger?.Invoke(
                    $"[SqliteHistoryStore] Purged {deletedUnits} unit(s) and {deletedUnloadRuns} unload run(s) before {cutoffLocal:yyyy-MM-dd}.");
            }

            return new HistoryPurgeResult(deletedUnits, deletedUnloadRuns, cutoffLocal);
        }, ct).ConfigureAwait(false);
    }

    public long DatabaseGeneration => Volatile.Read(ref _dbGeneration);

    public async Task FlushAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        await ExecuteWriteWithRecoveryAsync(async token =>
        {
            using var conn = await OpenConfiguredConnectionAsync(token).ConfigureAwait(false);
            await ExecuteNonQueryAsync(conn, "PRAGMA wal_checkpoint(PASSIVE);", token).ConfigureAwait(false);
            return 0;
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SyncCheckpoint>> QuerySyncCheckpointsAsync(
        IReadOnlyList<string>? machines = null,
        CancellationToken ct = default)
    {
        var (hasMachineFilter, normalizedMachines) = NormalizeMachines(machines);
        if (hasMachineFilter && normalizedMachines.Length == 0)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();
            return [];
        }

        return await ExecuteReadWithRecoveryAsync(async token =>
        {
            using var conn = await OpenConfiguredConnectionAsync(token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();

            var sql = new StringBuilder("SELECT ");
            sql.Append(SyncCheckpointSelectColumns);
            sql.Append(" FROM sync_checkpoints");

            AppendMachineAndTimeWhereClause(
                sql,
                cmd,
                machineColumn: "machine",
                hasMachineFilter: hasMachineFilter,
                machines: normalizedMachines,
                startTicks: null,
                endTicks: null);

            sql.Append(" ORDER BY machine COLLATE NOCASE, stream_kind");
            cmd.CommandText = sql.ToString();

            var results = new List<SyncCheckpoint>();
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(ReadSyncCheckpoint(reader));
            }

            return (IReadOnlyList<SyncCheckpoint>)results;
        }, ct).ConfigureAwait(false);
    }

    public async Task UpsertSyncCheckpointsAsync(IReadOnlyList<SyncCheckpoint> checkpoints, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (checkpoints is null || checkpoints.Count == 0 || !HasAnyValidCheckpoint(checkpoints))
            return;

        await ExecuteWriteWithRecoveryAsync(async token =>
        {
            using var conn = await OpenConfiguredConnectionAsync(token).ConfigureAwait(false);
            using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO sync_checkpoints (
                    machine, stream_kind, active_path, byte_offset, file_length, creation_utc_ticks,
                    head_sample_len, head_fingerprint, first_line_fingerprint,
                    tail_sample_len, tail_fingerprint, max_timestamp_ticks, updated_utc_ticks)
                VALUES (
                    @machine, @stream_kind, @active_path, @byte_offset, @file_length, @creation_utc_ticks,
                    @head_sample_len, @head_fingerprint, @first_line_fingerprint,
                    @tail_sample_len, @tail_fingerprint, @max_timestamp_ticks, @updated_utc_ticks)
                ON CONFLICT(machine, stream_kind) DO UPDATE SET
                    machine = excluded.machine,
                    active_path = excluded.active_path,
                    byte_offset = excluded.byte_offset,
                    file_length = excluded.file_length,
                    creation_utc_ticks = excluded.creation_utc_ticks,
                    head_sample_len = excluded.head_sample_len,
                    head_fingerprint = excluded.head_fingerprint,
                    first_line_fingerprint = excluded.first_line_fingerprint,
                    tail_sample_len = excluded.tail_sample_len,
                    tail_fingerprint = excluded.tail_fingerprint,
                    max_timestamp_ticks = excluded.max_timestamp_ticks,
                    updated_utc_ticks = excluded.updated_utc_ticks;
                """;

            var pMachine = cmd.Parameters.Add("@machine", SqliteType.Text);
            var pStreamKind = cmd.Parameters.Add("@stream_kind", SqliteType.Text);
            var pActivePath = cmd.Parameters.Add("@active_path", SqliteType.Text);
            var pByteOffset = cmd.Parameters.Add("@byte_offset", SqliteType.Integer);
            var pFileLength = cmd.Parameters.Add("@file_length", SqliteType.Integer);
            var pCreationUtcTicks = cmd.Parameters.Add("@creation_utc_ticks", SqliteType.Integer);
            var pHeadSampleLen = cmd.Parameters.Add("@head_sample_len", SqliteType.Integer);
            var pHeadFingerprint = cmd.Parameters.Add("@head_fingerprint", SqliteType.Integer);
            var pFirstLineFp = cmd.Parameters.Add("@first_line_fingerprint", SqliteType.Text);
            var pTailSampleLen = cmd.Parameters.Add("@tail_sample_len", SqliteType.Integer);
            var pTailFingerprint = cmd.Parameters.Add("@tail_fingerprint", SqliteType.Integer);
            var pMaxTsTicks = cmd.Parameters.Add("@max_timestamp_ticks", SqliteType.Integer);
            var pUpdatedUtcTicks = cmd.Parameters.Add("@updated_utc_ticks", SqliteType.Integer);
            await cmd.PrepareAsync(token).ConfigureAwait(false);

            foreach (var cp in checkpoints)
            {
                token.ThrowIfCancellationRequested();
                if (!IsValidCheckpoint(cp))
                    continue;

                pMachine.Value = cp.Machine.Trim();
                pStreamKind.Value = cp.StreamKind.Trim();
                pActivePath.Value = cp.ActivePath ?? string.Empty;
                pByteOffset.Value = cp.ByteOffset;
                pFileLength.Value = cp.FileLength;
                pCreationUtcTicks.Value = cp.CreationUtcTicks.HasValue ? cp.CreationUtcTicks.Value : DBNull.Value;
                pHeadSampleLen.Value = cp.HeadSampleLength;
                pHeadFingerprint.Value = unchecked((long)cp.HeadFingerprint);
                pFirstLineFp.Value = cp.FirstLineFingerprint ?? string.Empty;
                pTailSampleLen.Value = cp.TailSampleLength;
                pTailFingerprint.Value = unchecked((long)cp.TailFingerprint);
                pMaxTsTicks.Value = cp.MaxTimestampTicks;
                pUpdatedUtcTicks.Value = cp.UpdatedUtcTicks;

                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            await tx.CommitAsync(token).ConfigureAwait(false);
            return 0;
        }, ct).ConfigureAwait(false);
    }

    public void Dispose() => DisposeCore(TimeSpan.FromSeconds(5));

    internal void DisposeCore(TimeSpan waitTimeout)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        bool entered = false;
        try
        {
            entered = _writeGate.Wait(waitTimeout);
            using var poolConn = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(poolConn);
        }
        finally
        {
            if (entered)
            {
                _writeGate.Release();
                _writeGate.Dispose();
            }
            else
            {
                Interlocked.Exchange(ref _disposeGateOnRelease, 1);
                try
                {
                    if (_writeGate.CurrentCount > 0 && Interlocked.Exchange(ref _disposeGateOnRelease, 0) == 1)
                    {
                        _writeGate.Dispose();
                    }
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private void ReleaseWriteGate()
    {
        try
        {
            _writeGate.Release();
            if (Interlocked.Exchange(ref _disposeGateOnRelease, 0) == 1)
            {
                _writeGate.Dispose();
            }
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
    }

    private DateTime ComputeCutoffLocal(DateTime referenceLocal) =>
        DateTime.SpecifyKind(referenceLocal.Date.AddDays(-(_retentionDays - 1)), DateTimeKind.Local);

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _initialized))
            return;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await EnsureInitializedLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseWriteGate();
        }
    }

    private async Task EnsureInitializedLockedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _initialized))
            return;

        try
        {
            await InitializeSchemaCoreLockedAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorruptErrorCode or SqliteNotADbErrorCode)
        {
            await QuarantineAndReinitializeLockedAsync(ex, ct).ConfigureAwait(false);
            return;
        }

        Volatile.Write(ref _initialized, true);
    }

    private async Task<T> ExecuteReadWithRecoveryAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        await EnsureInitializedAsync(ct).ConfigureAwait(false);

        long generation = Volatile.Read(ref _dbGeneration);
        try
        {
            return await operation(ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorruptErrorCode or SqliteNotADbErrorCode)
        {
            await RecoverFromCorruptionAsync(generation, ex, ct).ConfigureAwait(false);
            return await operation(ct).ConfigureAwait(false);
        }
    }

    private async Task<T> ExecuteWriteWithRecoveryAsync<T>(Func<CancellationToken, Task<T>> operationLocked, CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await EnsureInitializedLockedAsync(ct).ConfigureAwait(false);
            try
            {
                return await operationLocked(ct).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorruptErrorCode or SqliteNotADbErrorCode)
            {
                await QuarantineAndReinitializeLockedAsync(ex, ct).ConfigureAwait(false);
                return await operationLocked(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseWriteGate();
        }
    }

    private async Task RecoverFromCorruptionAsync(long failedGeneration, SqliteException ex, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (Volatile.Read(ref _dbGeneration) == failedGeneration)
            {
                await QuarantineAndReinitializeLockedAsync(ex, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseWriteGate();
        }
    }

    private async Task QuarantineAndReinitializeLockedAsync(SqliteException ex, CancellationToken ct)
    {
        Volatile.Write(ref _initialized, false);
        SqliteConnection.ClearAllPools();

        string? quarantinedPath = QuarantineCorruptDatabaseFiles();
        _diagnosticLogger?.Invoke(
            $"[SqliteHistoryStore] Corrupt SQLite database detected (code {ex.SqliteErrorCode}: {ex.Message}). " +
            $"Moved to '{quarantinedPath ?? _databasePath}' and recreated clean schema.");

        await InitializeSchemaCoreLockedAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _initialized, true);
        Interlocked.Increment(ref _dbGeneration);
    }

    private async Task InitializeSchemaCoreLockedAsync(CancellationToken ct)
    {
        string? directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        // PRAGMA auto_vacuum = INCREMENTAL must be applied BEFORE creating tables or initializing WAL on a fresh DB.
        await ExecuteNonQueryAsync(
            conn,
            """
            PRAGMA auto_vacuum = INCREMENTAL;
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA busy_timeout = 5000;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -16000;
            """,
            ct).ConfigureAwait(false);

        await ExecuteNonQueryAsync(
            conn,
            """
            CREATE TABLE IF NOT EXISTS schema_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS units (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source TEXT NOT NULL,
                timestamp_ticks INTEGER NOT NULL,
                pmnt TEXT NOT NULL,
                panel_name TEXT NOT NULL,
                blu_name TEXT NOT NULL,
                errors_text TEXT NOT NULL,
                is_ng INTEGER NOT NULL,
                mes_result TEXT NOT NULL,
                UNIQUE(source, timestamp_ticks, panel_name, pmnt)
            );

            CREATE INDEX IF NOT EXISTS idx_units_ts_source
                ON units (timestamp_ticks, source);

            CREATE TABLE IF NOT EXISTS unload_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                machine TEXT NOT NULL,
                panel_name TEXT NOT NULL,
                timestamp_ticks INTEGER NOT NULL,
                otp_total_time_ms REAL NULL,
                aoi_result TEXT NOT NULL,
                aoi_defect_code TEXT NOT NULL,
                aoi_defect_grade TEXT NOT NULL,
                aoi_workstation TEXT NOT NULL,
                aoi_takt_time REAL NULL,
                aoi_abnormal_kind INTEGER NOT NULL,
                camera_log_path TEXT NOT NULL,
                otp_defect_code TEXT NOT NULL,
                otp_defect_value TEXT NOT NULL,
                test_result TEXT NOT NULL,
                roi_location TEXT NOT NULL,
                defect_codes TEXT NOT NULL,
                mes_result TEXT NOT NULL,
                mes_transaction_time TEXT NOT NULL,
                source_file TEXT NOT NULL,
                aoi_defects_json TEXT NULL,
                UNIQUE(machine, panel_name, timestamp_ticks)
            );

            CREATE INDEX IF NOT EXISTS idx_unload_ts_machine
                ON unload_runs (timestamp_ticks, machine);

            CREATE INDEX IF NOT EXISTS idx_unload_machine_panel
                ON unload_runs (machine COLLATE NOCASE, panel_name COLLATE NOCASE, timestamp_ticks DESC);

            CREATE TABLE IF NOT EXISTS sync_checkpoints (
                machine TEXT NOT NULL,
                stream_kind TEXT NOT NULL,
                active_path TEXT NOT NULL,
                byte_offset INTEGER NOT NULL,
                file_length INTEGER NOT NULL,
                creation_utc_ticks INTEGER NULL,
                head_sample_len INTEGER NOT NULL,
                head_fingerprint INTEGER NOT NULL,
                first_line_fingerprint TEXT NOT NULL,
                tail_sample_len INTEGER NOT NULL,
                tail_fingerprint INTEGER NOT NULL,
                max_timestamp_ticks INTEGER NOT NULL,
                updated_utc_ticks INTEGER NOT NULL,
                PRIMARY KEY (machine COLLATE NOCASE, stream_kind)
            );
            """,
            ct).ConfigureAwait(false);

        using var metaCmd = conn.CreateCommand();
        metaCmd.CommandText = "INSERT OR REPLACE INTO schema_meta (key, value) VALUES (@key, @value);";
        metaCmd.Parameters.Add("@key", SqliteType.Text).Value = SchemaVersionKey;
        metaCmd.Parameters.Add("@value", SqliteType.Text).Value = SchemaVersionValue;
        await metaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConfiguredConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await ExecuteNonQueryAsync(
                conn,
                """
                PRAGMA busy_timeout = 5000;
                PRAGMA synchronous = NORMAL;
                PRAGMA temp_store = MEMORY;
                PRAGMA cache_size = -16000;
                """,
                ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection conn, string sql, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ExecuteBatchDeleteAsync(
        SqliteConnection conn,
        string tableName,
        long cutoffTicks,
        CancellationToken ct)
    {
        string sql = tableName switch
        {
            "units" => """
                DELETE FROM units
                WHERE rowid IN (
                    SELECT rowid FROM units
                    WHERE timestamp_ticks < @cutoff
                    LIMIT 5000
                );
                """,
            "unload_runs" => """
                DELETE FROM unload_runs
                WHERE rowid IN (
                    SELECT rowid FROM unload_runs
                    WHERE timestamp_ticks < @cutoff
                    LIMIT 5000
                );
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(tableName))
        };

        int totalDeleted = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            int affected;
            using (var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false))
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.Add("@cutoff", SqliteType.Integer).Value = cutoffTicks;
                affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }

            totalDeleted += affected;
            if (affected < PurgeChunkSize)
                break;

            await default(ThreadPoolYieldAwaitable);
        }

        return totalDeleted;
    }

    private string? QuarantineCorruptDatabaseFiles()
    {
        string dir = Path.GetDirectoryName(_databasePath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(_databasePath);
        string ext = Path.GetExtension(_databasePath);
        if (string.IsNullOrEmpty(ext))
        {
            ext = ".db";
        }

        string stamp = _timeProvider.GetLocalNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        string candidateBase = Path.Combine(dir, $"{stem}.corrupt.{stamp}{ext}");
        int suffixCounter = 1;
        while (File.Exists(candidateBase) || File.Exists(candidateBase + "-wal") || File.Exists(candidateBase + "-shm"))
        {
            candidateBase = Path.Combine(dir, $"{stem}.corrupt.{stamp}.{suffixCounter++}{ext}");
        }

        string? movedMainPath = null;
        string[] sidecarSuffixes = ["", "-wal", "-shm", "-journal"];
        foreach (string suffix in sidecarSuffixes)
        {
            string source = _databasePath + suffix;
            if (!File.Exists(source))
                continue;

            string target = candidateBase + suffix;
            try
            {
                File.Move(source, target, overwrite: false);
                if (suffix.Length == 0)
                {
                    movedMainPath = target;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _diagnosticLogger?.Invoke($"[SqliteHistoryStore] Failed to move '{source}' to '{target}': {ex.Message}");
            }
        }

        return movedMainPath;
    }

    private UnloadRecordInfo ReadUnloadRecordInfo(SqliteDataReader reader)
    {
        string? defectsJson = reader.IsDBNull(19) ? null : reader.GetString(19);
        IReadOnlyList<AoiDefectPoint> defects = DeserializeAoiDefects(defectsJson);

        return new UnloadRecordInfo
        {
            Machine = reader.GetString(0),
            PanelName = reader.GetString(1),
            Timestamp = new DateTime(reader.GetInt64(2)),
            OtpTotalTimeMs = reader.IsDBNull(3) ? null : reader.GetDouble(3),
            AoiResult = reader.GetString(4),
            AoiDefectCode = reader.GetString(5),
            AoiDefectGrade = reader.GetString(6),
            AoiWorkStation = reader.GetString(7),
            AoiTaktTime = reader.IsDBNull(8) ? null : reader.GetDouble(8),
            AoiAbnormalKind = (AoiAbnormalKind)reader.GetInt32(9),
            CameraLogPath = reader.GetString(10),
            OtpDefectCode = reader.GetString(11),
            OtpDefectValue = reader.GetString(12),
            TestResult = reader.GetString(13),
            RoiLocation = reader.GetString(14),
            DefectCodes = reader.GetString(15),
            MesResult = reader.GetString(16),
            MesTransactionTime = reader.GetString(17),
            SourceFile = reader.GetString(18),
            AoiDefects = defects
        };
    }

    private static SyncCheckpoint ReadSyncCheckpoint(SqliteDataReader reader) =>
        new(
            Machine: reader.GetString(0),
            StreamKind: reader.GetString(1),
            ActivePath: reader.GetString(2),
            ByteOffset: reader.GetInt64(3),
            FileLength: reader.GetInt64(4),
            CreationUtcTicks: reader.IsDBNull(5) ? null : reader.GetInt64(5),
            HeadSampleLength: reader.GetInt32(6),
            HeadFingerprint: unchecked((ulong)reader.GetInt64(7)),
            FirstLineFingerprint: reader.GetString(8),
            TailSampleLength: reader.GetInt32(9),
            TailFingerprint: unchecked((ulong)reader.GetInt64(10)),
            MaxTimestampTicks: reader.GetInt64(11),
            UpdatedUtcTicks: reader.GetInt64(12));

    private IReadOnlyList<AoiDefectPoint> DeserializeAoiDefects(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize(json, OtpCompactJsonContext.Default.AoiDefectPointArray) ?? [];
        }
        catch (JsonException ex)
        {
            _diagnosticLogger?.Invoke($"[SqliteHistoryStore] Failed to deserialize AOI defects JSON: {ex.Message}");
            return [];
        }
    }

    private static object SerializeAoiDefectsOrNull(IReadOnlyList<AoiDefectPoint>? defects)
    {
        if (defects is null || defects.Count == 0)
            return DBNull.Value;

        AoiDefectPoint[] array = defects as AoiDefectPoint[] ?? [.. defects];
        return JsonSerializer.Serialize(array, OtpCompactJsonContext.Default.AoiDefectPointArray);
    }

    private static string FormatErrors(IReadOnlyList<string>? errors)
    {
        if (errors is null || errors.Count == 0)
            return string.Empty;

        if (errors.Count == 1)
            return errors[0] ?? string.Empty;

        return string.Join('|', errors);
    }

    private static bool HasAnyEligibleUnit(IReadOnlyList<UnitRecord> units, long cutoffTicks)
    {
        for (int i = 0; i < units.Count; i++)
        {
            if (units[i]?.Timestamp is { } ts && ts.Ticks >= cutoffTicks)
                return true;
        }

        return false;
    }

    private static bool HasAnyEligibleUnloadRun(IReadOnlyList<UnloadRecordInfo> runs, long cutoffTicks)
    {
        for (int i = 0; i < runs.Count; i++)
        {
            if (runs[i]?.Timestamp is { } ts && ts.Ticks >= cutoffTicks)
                return true;
        }

        return false;
    }

    private static bool IsValidCheckpoint(SyncCheckpoint? checkpoint) =>
        checkpoint is not null &&
        !string.IsNullOrWhiteSpace(checkpoint.Machine) &&
        !string.IsNullOrWhiteSpace(checkpoint.StreamKind);

    private static bool HasAnyValidCheckpoint(IReadOnlyList<SyncCheckpoint> checkpoints)
    {
        for (int i = 0; i < checkpoints.Count; i++)
        {
            if (IsValidCheckpoint(checkpoints[i]))
                return true;
        }

        return false;
    }

    private static (bool HasFilter, string[] Machines) NormalizeMachines(IReadOnlyList<string>? machines)
    {
        if (machines is null)
            return (false, []);

        if (machines.Count == 0)
            return (true, []);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(machines.Count);
        for (int i = 0; i < machines.Count; i++)
        {
            string? raw = machines[i];
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string trimmed = raw.Trim();
            if (seen.Add(trimmed))
            {
                list.Add(trimmed);
            }
        }

        return (true, list.Count == 0 ? [] : [.. list]);
    }

    private static void AppendMachineAndTimeWhereClause(
        StringBuilder sql,
        SqliteCommand cmd,
        string machineColumn,
        bool hasMachineFilter,
        string[] machines,
        long? startTicks,
        long? endTicks)
    {
        bool hasWhere = false;

        if (startTicks.HasValue)
        {
            sql.Append(" WHERE timestamp_ticks >= @startTicks");
            cmd.Parameters.Add("@startTicks", SqliteType.Integer).Value = startTicks.Value;
            hasWhere = true;
        }

        if (endTicks.HasValue)
        {
            sql.Append(hasWhere ? " AND " : " WHERE ");
            sql.Append("timestamp_ticks <= @endTicks");
            cmd.Parameters.Add("@endTicks", SqliteType.Integer).Value = endTicks.Value;
            hasWhere = true;
        }

        if (hasMachineFilter && machines.Length > 0)
        {
            sql.Append(hasWhere ? " AND " : " WHERE ");
            sql.Append(machineColumn);
            sql.Append(" COLLATE NOCASE IN (");
            for (int i = 0; i < machines.Length; i++)
            {
                if (i > 0)
                    sql.Append(", ");

                string paramName = $"@m{i}";
                sql.Append(paramName);
                cmd.Parameters.Add(paramName, SqliteType.Text).Value = machines[i];
            }

            sql.Append(')');
        }
    }

    private static long SubtractBoundaryMarginClamped(long ticks)
    {
        long marginTicks = UnloadBoundaryMargin.Ticks;
        return ticks > DateTime.MinValue.Ticks + marginTicks
            ? ticks - marginTicks
            : DateTime.MinValue.Ticks;
    }

    private static long AddBoundaryMarginClamped(long ticks)
    {
        long marginTicks = UnloadBoundaryMargin.Ticks;
        return ticks < DateTime.MaxValue.Ticks - marginTicks
            ? ticks + marginTicks
            : DateTime.MaxValue.Ticks;
    }

    private static string GetLocalAppDataDatabasePath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        return Path.Combine(localAppData, "OTPSoftware", "data", "otp-history.db");
    }

    private static bool IsNetworkDriveRoot(string pathRoot)
    {
        string driveCandidate = pathRoot;
        if (driveCandidate.Length >= 6 &&
            driveCandidate[0] is '\\' or '/' &&
            driveCandidate[1] is '\\' or '/' &&
            driveCandidate[2] is '?' or '.' &&
            driveCandidate[3] is '\\' or '/' &&
            char.IsAsciiLetter(driveCandidate[4]) &&
            driveCandidate[5] == ':')
        {
            driveCandidate = string.Concat(driveCandidate.AsSpan(4, 2), "\\");
        }

        try
        {
            return new DriveInfo(driveCandidate).DriveType == DriveType.Network;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Yields execution back to the ThreadPool without capturing or posting back to any caller <see cref="SynchronizationContext"/>.
    /// </summary>
    private readonly struct ThreadPoolYieldAwaitable : ICriticalNotifyCompletion
    {
        public ThreadPoolYieldAwaitable GetAwaiter() => this;
        public bool IsCompleted => false;
        public void OnCompleted(Action continuation) => Queue(continuation);
        public void UnsafeOnCompleted(Action continuation) => Queue(continuation);
        public void GetResult() { }

        private static void Queue(Action continuation) =>
            ThreadPool.UnsafeQueueUserWorkItem(static state => ((Action)state!)(), continuation);
    }
}
