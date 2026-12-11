using HD.ReportCenter.Application.CoreValidation;
using Newtonsoft.Json.Linq;

namespace HD.ReportCenter.Tests;

/// <summary>
/// 跨库型同步包导入绑定验证（康宁场景：Oracle 源 → SqlServer 目标）：
/// 源数据集落库绑定源数据源、任务写入绑定目标数据源，两者互不串绑；
/// 源类型不一致硬拒绝；缺省源数据源时回退目标（旧客户端兼容）。
/// </summary>
public sealed class PocDataSyncCrossDbImportTests : IDisposable
{
    private readonly PocDataSyncTestEnvironment _env = new();

    /// <summary>释放测试环境持有的共享连接与 SQLite 内存库，并清理同步包导入写下的审计临时目录。</summary>
    public void Dispose()
    {
        _env.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>播种康宁同款两个数据源：Oracle 源（kn_his_oracle）与 SqlServer 目标（hlyy_target）。</summary>
    private async Task SeedDataSourcesAsync()
    {
        await _env.DataAssetService.SaveDataSourceAsync("kn_his_oracle", new PocDataSourceInput(
            "kn_his_oracle", "康宁HIS Oracle", "Oracle", "10.255.255.1", 1521, "orclpdb",
            "reader", "secret", 30, 20_000, Enabled: true, Revision: 0));
        await _env.DataAssetService.SaveDataSourceAsync("hlyy_target", new PocDataSourceInput(
            "hlyy_target", "合理用药 SqlServer", "SqlServer", "10.255.255.2", 1433, "hd_rational_drug",
            "writer", "secret", 30, 20_000, Enabled: true, Revision: 0));
    }

    /// <summary>构造一份最小合法同步包：Oracle 源数据集 + 单列映射 + Daily 调度。</summary>
    private static PocDataSyncPackage BuildOracleSourcePackage() => new(
        PocDataSyncPackageFormat.PackageKind,
        PocDataSyncPackageFormat.PackageVersion,
        DateTimeOffset.Now,
        "sync_kn_demo",
        new PocDataSyncPackageDataset(
            "sync_src_sync_kn_demo",
            "康宁HIS-演示视图(V_HLYY_DEMO)",
            "kn_his_oracle",
            "Oracle",
            "SELECT CARD_NO FROM EHIS.V_HLYY_DEMO",
            JObject.Parse("""
                {
                  "variables": [],
                  "fields": [
                    { "code": "CARD_NO", "displayName": "卡号", "dataType": "string", "description": "卡号" }
                  ]
                }
                """),
            300,
            1000,
            true),
        "hlyy_target",
        "SqlServer",
        "sync_tgt_demo",
        "TruncateFirst",
        "Daily",
        "02:00",
        0,
        new[]
        {
            new PocSyncColumnMapping("CARD_NO", "card_no", "string", 32, false, Array.Empty<PocSyncConverterStep>()),
        },
        ScheduleCron: null);

    /// <summary>验证跨库导入绑定：数据集绑源数据源、任务绑目标数据源，互不串绑。</summary>
    [Fact]
    public async Task Import_binds_dataset_to_source_and_task_to_target()
    {
        await SeedDataSourcesAsync();
        var package = BuildOracleSourcePackage();

        var result = await _env.PackageService.ImportAsync(new PocDataSyncImportRequest(
            package, "hlyy_target", "Create", DryRunPerformed: false, SourceDataSourceCode: "kn_his_oracle"));

        Assert.Equal("Created", result.DatasetAction);
        var dataset = await _env.DataAssets.GetDatasetAsync(package.SourceDataset.Code);
        Assert.NotNull(dataset);
        Assert.Equal("kn_his_oracle", dataset.DataSourceCode);

        var task = await _env.SyncStore.GetTaskAsync(package.TaskCode);
        Assert.NotNull(task);
        Assert.Equal("hlyy_target", task.TargetDataSourceCode);
    }

    /// <summary>验证源类型不一致硬拒绝：源选了 SqlServer 而包内源数据集声明 Oracle。</summary>
    [Fact]
    public async Task Import_rejects_source_type_mismatch()
    {
        await SeedDataSourcesAsync();
        var package = BuildOracleSourcePackage();

        var exception = await Assert.ThrowsAsync<PocDataSyncException>(() =>
            _env.PackageService.ImportAsync(new PocDataSyncImportRequest(
                package, "hlyy_target", "Create", DryRunPerformed: false, SourceDataSourceCode: "hlyy_target")));

        Assert.Equal("SYNC_SOURCE_DATA_SOURCE_TYPE_MISMATCH", exception.Code);
    }

    /// <summary>验证旧客户端兼容：缺省源数据源时回退目标数据源，数据集与任务同绑定（源/目标同库迁移语义不变）。</summary>
    [Fact]
    public async Task Import_without_source_falls_back_to_target_binding()
    {
        await SeedDataSourcesAsync();
        // 回退场景源/目标同绑 SqlServer，包内源数据集类型需与之一致才能过硬校验。
        var package = BuildOracleSourcePackage() with
        {
            SourceDataset = BuildOracleSourcePackage().SourceDataset with { DataSourceType = "SqlServer" },
        };

        var result = await _env.PackageService.ImportAsync(new PocDataSyncImportRequest(
            package, "hlyy_target", "Create", DryRunPerformed: false, SourceDataSourceCode: null));

        Assert.Equal("Created", result.DatasetAction);
        var dataset = await _env.DataAssets.GetDatasetAsync(package.SourceDataset.Code);
        Assert.NotNull(dataset);
        Assert.Equal("hlyy_target", dataset.DataSourceCode);
    }

    /// <summary>
    /// 复现康宁现场的操作序列：先导过旧版包（任务后来被删，源数据集仍在），再导新版包——
    /// Create 模式撞 SYNC_DATASET_CONTENT_MISMATCH；Replace 模式用包内定义更新数据集，
    /// 且数据集重绑到源数据源（而非目标数据源）、任务仍绑目标数据源。
    /// </summary>
    [Fact]
    public async Task Replace_import_updates_existing_dataset_and_rebinds_it_to_source()
    {
        await SeedDataSourcesAsync();
        var legacyPackage = BuildOracleSourcePackage();
        await _env.PackageService.ImportAsync(new PocDataSyncImportRequest(
            legacyPackage, "hlyy_target", "Create", DryRunPerformed: false, SourceDataSourceCode: "kn_his_oracle"));

        // 现场只删了旧任务，源数据集留在库里；新版包同编码数据集的取数 SQL 已变。
        await _env.SyncStore.DeleteTaskAsync(legacyPackage.TaskCode);
        var currentPackage = BuildOracleSourcePackage() with
        {
            SourceDataset = BuildOracleSourcePackage().SourceDataset with
            {
                QueryText = "SELECT ROWNUM AS ID, CARD_NO FROM EHIS.V_HLYY_DEMO WHERE NVL(STATUS, '1') = '1'",
            },
        };

        var createRejected = await Assert.ThrowsAsync<PocDataSyncException>(() =>
            _env.PackageService.ImportAsync(new PocDataSyncImportRequest(
                currentPackage, "hlyy_target", "Create", DryRunPerformed: false, SourceDataSourceCode: "kn_his_oracle")));
        Assert.Equal("SYNC_DATASET_CONTENT_MISMATCH", createRejected.Code);

        var result = await _env.PackageService.ImportAsync(new PocDataSyncImportRequest(
            currentPackage, "hlyy_target", "Replace", DryRunPerformed: false, SourceDataSourceCode: "kn_his_oracle"));

        Assert.Equal("Replaced", result.DatasetAction);
        var dataset = await _env.DataAssets.GetDatasetAsync(currentPackage.SourceDataset.Code);
        Assert.NotNull(dataset);
        Assert.Equal(currentPackage.SourceDataset.QueryText, dataset.QueryText);
        Assert.Equal("kn_his_oracle", dataset.DataSourceCode);
        var task = await _env.SyncStore.GetTaskAsync(currentPackage.TaskCode);
        Assert.NotNull(task);
        Assert.Equal("hlyy_target", task.TargetDataSourceCode);
    }
}
