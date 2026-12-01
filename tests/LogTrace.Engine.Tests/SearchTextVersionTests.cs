using LogTrace.Engine.Cases;
using LogTrace.Engine.Plants;
using LogTrace.Engine.Storage;
using LogTrace.Tests.Support;
using Microsoft.Data.Sqlite;

namespace LogTrace.Engine.Tests;

// 開啟後第一次搜尋不必掃過所有事件檢查搜尋用文字（#238）：寫入事件時記錄搜尋用文字對應的內容版本。
// 測試資料：tests/fixtures/multi-day（虛構）
public sealed class SearchTextVersionTests : IDisposable
{
    readonly TempFolder _tmp = new();

    public void Dispose() => _tmp.Dispose();

    string ImportCase()
    {
        using var c = new CaseLibrary(Path.Combine(_tmp.Path, "Cases")).Create("案件一", PlantConfig.Default);
        c.Import(TempFolder.Fixture("multi-day"));
        return Path.Combine(c.Folder, Case.DatabaseFileName);
    }

    static void Exec(string db, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void 匯入後記錄已完整_開啟後不再檢查()
    {
        var db = ImportCase();
        // 刻意刪掉一筆搜尋用文字：記錄與內容版本相同時不檢查，所以不會補上（證明沒有掃過所有事件）
        Exec(db, "DELETE FROM event_search WHERE seq = 1");

        using var store = new SqliteEventStore(db);
        Assert.Equal(0, store.EnsureSearchText());
    }

    [Fact]
    public void 沒有記錄的舊案件_檢查一次補上_之後記錄已完整()
    {
        var db = ImportCase();
        Exec(db, "DELETE FROM meta WHERE key = 'search_text_version'; DELETE FROM event_search WHERE seq IN (1, 2)");

        using (var store = new SqliteEventStore(db))
            Assert.Equal(2, store.EnsureSearchText());

        Exec(db, "DELETE FROM event_search WHERE seq = 3");
        using (var store = new SqliteEventStore(db))
            Assert.Equal(0, store.EnsureSearchText()); // 已有記錄：不再檢查
    }
}
