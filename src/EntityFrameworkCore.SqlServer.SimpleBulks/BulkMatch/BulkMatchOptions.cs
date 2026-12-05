namespace EntityFrameworkCore.SqlServer.SimpleBulks.BulkMatch;

public class BulkMatchOptions : BulkOptions
{
    public static readonly BulkMatchOptions DefaultOptions = new BulkMatchOptions();

    public bool CreateIndexOnTempTable { get; set; }

    public string Collation { get; set; } = Constants.DefaultCollation;
}
