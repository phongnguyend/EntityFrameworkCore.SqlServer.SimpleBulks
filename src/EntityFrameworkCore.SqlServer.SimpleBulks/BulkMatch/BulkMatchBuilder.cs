using EntityFrameworkCore.SqlServer.SimpleBulks.Extensions;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EntityFrameworkCore.SqlServer.SimpleBulks.BulkMatch;

public class BulkMatchBuilder<T>
{
    private TableInfor<T> _table;
    private IReadOnlyCollection<string> _matchKeys;
    private IReadOnlyCollection<string> _returnedColumns;
    private BulkMatchOptions _options = BulkMatchOptions.DefaultOptions;
    private readonly ConnectionContext _connectionContext;

    public BulkMatchBuilder(ConnectionContext connectionContext)
    {
        _connectionContext = connectionContext;
    }

    public BulkMatchBuilder<T> WithTable(TableInfor<T> table)
    {
        _table = table;
        _matchKeys = _table?.FlattenProperties(_matchKeys) ?? _matchKeys;
        _returnedColumns = _table?.FlattenProperties(_returnedColumns) ?? _returnedColumns;
        return this;
    }

    public BulkMatchBuilder<T> WithMatchedColumns(IReadOnlyCollection<string> matchedColumns)
    {
        _matchKeys = matchedColumns;
        _matchKeys = _table?.FlattenProperties(_matchKeys) ?? _matchKeys;
        return this;
    }

    public BulkMatchBuilder<T> WithMatchedColumns(Expression<Func<T, object>> matchedColumnsSelector)
    {
        var matchedColumn = matchedColumnsSelector.Body.GetMemberName();
        _matchKeys = string.IsNullOrEmpty(matchedColumn) ? matchedColumnsSelector.Body.GetMemberNames() : new List<string> { matchedColumn };
        _matchKeys = _table?.FlattenProperties(_matchKeys) ?? _matchKeys;
        return this;
    }

    public BulkMatchBuilder<T> WithReturnedColumns(IReadOnlyCollection<string> returnedColumns)
    {
        _returnedColumns = returnedColumns;
        _returnedColumns = _table?.FlattenProperties(_returnedColumns) ?? _returnedColumns;
        return this;
    }

    public BulkMatchBuilder<T> WithReturnedColumns(Expression<Func<T, object>> returnedColumnsSelector)
    {
        _returnedColumns = returnedColumnsSelector.Body.GetMemberNames().ToArray();
        _returnedColumns = _table?.FlattenProperties(_returnedColumns) ?? _returnedColumns;
        return this;
    }

    public BulkMatchBuilder<T> WithBulkOptions(BulkMatchOptions options)
    {
        _options = options ?? BulkMatchOptions.DefaultOptions;
        return this;
    }

    private IReadOnlyCollection<string> GetKeys()
    {
        return _table.IncludeDiscriminator(_matchKeys);
    }

    private string CreateIndex(string tableName)
    {
        return $"CREATE NONCLUSTERED INDEX [Idx_Id] ON {tableName} ({string.Join(",", GetKeys().Select(x => $"[{x.Replace("]", "]]")}]"))});";
    }

    private string CreateJoinCondition(DataTable dataTable)
    {
        var keys = GetKeys();

        return string.Join(" AND ", keys.Select(x =>
        {
            string collation = !string.IsNullOrEmpty(_options.Collation) && dataTable.Columns[x].DataType == typeof(string) ?
            $" COLLATE {_options.Collation}" : string.Empty;
            return $"a.[{_table.GetDbColumnName(x)}]{collation} = b.[{x}]{collation}";
        }));
    }

    private string CreateSelectStatement(string colunmName)
    {
        return $"a.[{_table.GetDbColumnName(colunmName)}] as [{colunmName}]";
    }

    private void Log(string message)
    {
        _options?.LogTo?.Invoke($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [BulkMatch]: {message}");
    }

    public List<T> Execute(IReadOnlyCollection<T> machedValues)
    {
        var tempTableName = $"[#{Guid.NewGuid()}]";

        var dataTable = machedValues.ToDataTable(new DataTableOptions
        {
            PropertyNames = _matchKeys,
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

        var selectQueryBuilder = new StringBuilder();
        selectQueryBuilder.AppendLine($"SELECT {string.Join(", ", _returnedColumns.Select(x => CreateSelectStatement(x)))} ");
        selectQueryBuilder.AppendLine($"FROM {_table.SchemaQualifiedTableName} a JOIN {tempTableName} b ON " + joinCondition);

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

        var selectQuery = selectQueryBuilder.ToString();

        Log($"Begin matching:{Environment.NewLine}{selectQuery}");

        var results = new List<T>();

        using var updateCommand = _connectionContext.CreateTextCommand(selectQuery, _options);
        using var reader = updateCommand.ExecuteReader();
        while (reader.Read())
        {
            T obj = (T)Activator.CreateInstance(typeof(T));

            foreach (var propName in _returnedColumns)
            {
                if (!Equals(reader[propName], DBNull.Value))
                {
                    PropertiesCache<T>.SetPropertyValue(propName, obj, reader[propName], _table.ValueConverters);
                }
            }

            results.Add(obj);
        }

        Log($"End matching.");

        return results;
    }

    public async Task<List<T>> ExecuteAsync(IReadOnlyCollection<T> machedValues, CancellationToken cancellationToken = default)
    {
        var tempTableName = $"[#{Guid.NewGuid()}]";

        var dataTable = await machedValues.ToDataTableAsync(new DataTableOptions
        {
            PropertyNames = _matchKeys,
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

        var selectQueryBuilder = new StringBuilder();
        selectQueryBuilder.AppendLine($"SELECT {string.Join(", ", _returnedColumns.Select(x => CreateSelectStatement(x)))} ");
        selectQueryBuilder.AppendLine($"FROM {_table.SchemaQualifiedTableName} a JOIN {tempTableName} b ON " + joinCondition);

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

        var selectQuery = selectQueryBuilder.ToString();

        Log($"Begin matching:{Environment.NewLine}{selectQuery}");

        var results = new List<T>();

        using var updateCommand = _connectionContext.CreateTextCommand(selectQuery, _options);
        using var reader = await updateCommand.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            T obj = (T)Activator.CreateInstance(typeof(T));

            foreach (var propName in _returnedColumns)
            {
                if (!Equals(reader[propName], DBNull.Value))
                {
                    PropertiesCache<T>.SetPropertyValue(propName, obj, reader[propName], _table.ValueConverters);
                }
            }

            results.Add(obj);
        }

        Log($"End matching.");

        return results;
    }
}
