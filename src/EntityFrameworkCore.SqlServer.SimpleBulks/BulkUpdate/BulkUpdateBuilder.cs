using EntityFrameworkCore.SqlServer.SimpleBulks.Extensions;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EntityFrameworkCore.SqlServer.SimpleBulks.BulkUpdate;

public class BulkUpdateBuilder<T>
{
    private TableInfor<T> _table;
    private IReadOnlyCollection<string> _updateKeys;
    private IReadOnlyCollection<string> _columnNames;
    private BulkUpdateOptions _options = BulkUpdateOptions.DefaultOptions;
    private readonly ConnectionContext _connectionContext;

    public BulkUpdateBuilder(ConnectionContext connectionContext)
    {
        _connectionContext = connectionContext;
    }

    public BulkUpdateBuilder<T> ToTable(TableInfor<T> table)
    {
        _table = table;
        _updateKeys = _table?.FlattenProperties(_updateKeys) ?? _updateKeys;
        _columnNames = _table?.FlattenProperties(_columnNames) ?? _columnNames;
        return this;
    }

    public BulkUpdateBuilder<T> WithId(IReadOnlyCollection<string> idColumns)
    {
        _updateKeys = idColumns;
        _updateKeys = _table?.FlattenProperties(_updateKeys) ?? _updateKeys;
        return this;
    }

    public BulkUpdateBuilder<T> WithId(Expression<Func<T, object>> idSelector)
    {
        var idColumn = idSelector.Body.GetMemberName();
        _updateKeys = string.IsNullOrEmpty(idColumn) ? idSelector.Body.GetMemberNames() : new List<string> { idColumn };
        _updateKeys = _table?.FlattenProperties(_updateKeys) ?? _updateKeys;
        return this;
    }

    public BulkUpdateBuilder<T> WithColumns(IReadOnlyCollection<string> columnNames)
    {
        _columnNames = columnNames;
        _columnNames = _table?.FlattenProperties(_columnNames) ?? _columnNames;
        return this;
    }

    public BulkUpdateBuilder<T> WithColumns(Expression<Func<T, object>> columnNamesSelector)
    {
        _columnNames = columnNamesSelector.Body.GetMemberNames().ToArray();
        _columnNames = _table?.FlattenProperties(_columnNames) ?? _columnNames;
        return this;
    }

    public BulkUpdateBuilder<T> WithBulkOptions(BulkUpdateOptions options)
    {
        _options = options ?? BulkUpdateOptions.DefaultOptions;
        return this;
    }

    private string CreateSetStatement(string prop, string leftTable, string rightTable)
    {
        return _table.CreateSetClause(prop, leftTable, rightTable, _options.ConfigureSetClause);
    }

    private string CreateSetStatement(string prop)
    {
        return _table.CreateSetClause(prop, _options.ConfigureSetClause);
    }

    private string CreateWhereStatement(string prop)
    {
        string sqlOperator = "=";

        return $"[{_table.GetDbColumnName(prop)}] {sqlOperator} {_table.CreateParameterName(prop)}";
    }

    private void Log(string message)
    {
        _options?.LogTo?.Invoke($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [BulkUpdate]: {message}");
    }

    private void LogParameters(List<ParameterInfo> parameters)
    {
        if (_options?.LogTo == null)
        {
            return;
        }

        foreach (var parameter in parameters)
        {
            _options.LogTo?.Invoke($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [BulkUpdate][Parameter]: {parameter}");
        }
    }

    private IReadOnlyCollection<string> GetKeys()
    {
        return _table.IncludeDiscriminator(_updateKeys);
    }

    private string CreateIndex(string tableName)
    {
        return $"CREATE NONCLUSTERED INDEX [Idx_Id] ON {tableName} ({string.Join(",", GetKeys().Select(x => $"[{x.Replace("]", "]]")}]"))});";
    }

    private string CreateJoinCondition(DataTable dataTable)
    {
        var keys = GetKeys();

        return string.Join(" and ", keys.Select(x =>
        {
            string collation = !string.IsNullOrEmpty(_options.Collation) && dataTable.Columns[x].DataType == typeof(string) ?
            $" COLLATE {_options.Collation}" : string.Empty;
            return $"a.[{_table.GetDbColumnName(x)}]{collation} = b.[{x}]{collation}";
        }));
    }

    private string CreateWhereCondition()
    {
        var keys = GetKeys();

        return string.Join(" AND ", keys.Select(x =>
        {
            return CreateWhereStatement(x);
        }));
    }

    public BulkUpdateResult Execute(IReadOnlyCollection<T> data)
    {
        if (data.Count == 1)
        {
            return SingleUpdate(data.First());
        }

        var tempTableName = $"[#{Guid.NewGuid()}]";

        var propertyNamesIncludeId = _columnNames.ToList();
        propertyNamesIncludeId.AddRange(_updateKeys);

        var dataTable = data.ToDataTable(new DataTableOptions
        {
            PropertyNames = propertyNamesIncludeId,
            ValueConverters = _table.ValueConverters,
            AddIndexNumberColumn = false,
            Discriminator = _table.Discriminator
        });
        var sqlCreateTemptable = dataTable.GenerateTableDefinition(tempTableName, null, _table.ColumnTypeMappings);
        if (_options.CreateIndexOnTempTable)
        {
            sqlCreateTemptable += $"\n{CreateIndex(tempTableName)}";
        }


        var joinCondition = CreateJoinCondition(dataTable);

        var updateStatementBuilder = new StringBuilder();
        updateStatementBuilder.AppendLine("UPDATE a SET");
        updateStatementBuilder.AppendLine(string.Join("," + Environment.NewLine, _columnNames.Select(x => CreateSetStatement(x, "a", "b"))));
        updateStatementBuilder.AppendLine($"FROM {_table.SchemaQualifiedTableName} a JOIN {tempTableName} b ON " + joinCondition);

        _connectionContext.EnsureOpen();

        Log($"Begin creating temp table:{Environment.NewLine}{sqlCreateTemptable}");
        using (var createTemptableCommand = _connectionContext.CreateTextCommand(sqlCreateTemptable, _options))
        {
            createTemptableCommand.ExecuteNonQuery();
        }
        Log("End creating temp table.");

        Log($"Begin executing SqlBulkCopy. TableName: {tempTableName}");
        _connectionContext.SqlBulkCopy(dataTable, tempTableName, null, _options);
        Log("End executing SqlBulkCopy.");

        var sqlUpdateStatement = updateStatementBuilder.ToString();

        Log($"Begin updating:{Environment.NewLine}{sqlUpdateStatement}");
        using var updateCommand = _connectionContext.CreateTextCommand(sqlUpdateStatement, _options);
        var affectedRows = updateCommand.ExecuteNonQuery();
        Log("End updating.");

        return new BulkUpdateResult
        {
            AffectedRows = affectedRows
        };
    }

    public BulkUpdateResult SingleUpdate(T dataToUpdate)
    {
        var whereCondition = CreateWhereCondition();

        var updateStatementBuilder = new StringBuilder();
        updateStatementBuilder.AppendLine($"UPDATE {_table.SchemaQualifiedTableName} SET");
        updateStatementBuilder.AppendLine(string.Join("," + Environment.NewLine, _columnNames.Select(x => CreateSetStatement(x))));
        updateStatementBuilder.AppendLine($"WHERE {whereCondition}");

        var sqlUpdateStatement = updateStatementBuilder.ToString();

        var propertyNamesIncludeId = _columnNames.ToList();
        propertyNamesIncludeId.AddRange(_updateKeys);

        Log($"Begin updating:{Environment.NewLine}{sqlUpdateStatement}");

        using var updateCommand = _connectionContext.CreateTextCommand(sqlUpdateStatement, _options);

        LogParameters(_table.CreateSqlParameters(updateCommand, dataToUpdate, propertyNamesIncludeId, includeDiscriminator: true, autoAdd: true));

        _connectionContext.EnsureOpen();

        var affectedRow = updateCommand.ExecuteNonQuery();

        Log($"End updating.");

        return new BulkUpdateResult
        {
            AffectedRows = affectedRow
        };
    }

    public async Task<BulkUpdateResult> ExecuteAsync(IReadOnlyCollection<T> data, CancellationToken cancellationToken = default)
    {
        if (data.Count == 1)
        {
            return await SingleUpdateAsync(data.First(), cancellationToken);
        }

        var tempTableName = $"[#{Guid.NewGuid()}]";

        var propertyNamesIncludeId = _columnNames.ToList();
        propertyNamesIncludeId.AddRange(_updateKeys);

        var dataTable = await data.ToDataTableAsync(new DataTableOptions
        {
            PropertyNames = propertyNamesIncludeId,
            ValueConverters = _table.ValueConverters,
            AddIndexNumberColumn = false,
            Discriminator = _table.Discriminator
        }, cancellationToken);
        var sqlCreateTemptable = dataTable.GenerateTableDefinition(tempTableName, null, _table.ColumnTypeMappings);
        if (_options.CreateIndexOnTempTable)
        {
            sqlCreateTemptable += $"\n{CreateIndex(tempTableName)}";
        }


        var joinCondition = CreateJoinCondition(dataTable);

        var updateStatementBuilder = new StringBuilder();
        updateStatementBuilder.AppendLine("UPDATE a SET");
        updateStatementBuilder.AppendLine(string.Join("," + Environment.NewLine, _columnNames.Select(x => CreateSetStatement(x, "a", "b"))));
        updateStatementBuilder.AppendLine($"FROM {_table.SchemaQualifiedTableName} a JOIN {tempTableName} b ON " + joinCondition);

        await _connectionContext.EnsureOpenAsync(cancellationToken);

        Log($"Begin creating temp table:{Environment.NewLine}{sqlCreateTemptable}");
        using (var createTemptableCommand = _connectionContext.CreateTextCommand(sqlCreateTemptable, _options))
        {
            await createTemptableCommand.ExecuteNonQueryAsync(cancellationToken);
        }
        Log("End creating temp table.");

        Log($"Begin executing SqlBulkCopy. TableName: {tempTableName}");
        await _connectionContext.SqlBulkCopyAsync(dataTable, tempTableName, null, _options, cancellationToken);
        Log("End executing SqlBulkCopy.");

        var sqlUpdateStatement = updateStatementBuilder.ToString();

        Log($"Begin updating:{Environment.NewLine}{sqlUpdateStatement}");
        using var updateCommand = _connectionContext.CreateTextCommand(sqlUpdateStatement, _options);
        var affectedRows = await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        Log("End updating.");

        return new BulkUpdateResult
        {
            AffectedRows = affectedRows
        };
    }

    public async Task<BulkUpdateResult> SingleUpdateAsync(T dataToUpdate, CancellationToken cancellationToken = default)
    {
        var whereCondition = CreateWhereCondition();

        var updateStatementBuilder = new StringBuilder();
        updateStatementBuilder.AppendLine($"UPDATE {_table.SchemaQualifiedTableName} SET");
        updateStatementBuilder.AppendLine(string.Join("," + Environment.NewLine, _columnNames.Select(x => CreateSetStatement(x))));
        updateStatementBuilder.AppendLine($"WHERE {whereCondition}");

        var sqlUpdateStatement = updateStatementBuilder.ToString();

        var propertyNamesIncludeId = _columnNames.ToList();
        propertyNamesIncludeId.AddRange(_updateKeys);

        Log($"Begin updating:{Environment.NewLine}{sqlUpdateStatement}");

        using var updateCommand = _connectionContext.CreateTextCommand(sqlUpdateStatement, _options);

        LogParameters(_table.CreateSqlParameters(updateCommand, dataToUpdate, propertyNamesIncludeId, includeDiscriminator: true, autoAdd: true));

        await _connectionContext.EnsureOpenAsync(cancellationToken);

        var affectedRow = await updateCommand.ExecuteNonQueryAsync(cancellationToken);

        Log($"End updating.");

        return new BulkUpdateResult
        {
            AffectedRows = affectedRow
        };
    }
}
