// C# twin of sql-injection/SafeConstantQuery: the same control flow, types and API calls as the Calor function.

namespace SqlInjectionBenchmark;

public interface db
{
    void execute(string query);
    void execute_param(string query, string value);
    void query(string query);
}

public class SqlEscaping
{
    public static string Escape(string value)
    {
        return value.Replace("'", "''");
    }
}

public static class Functions
{
    public static string SafeConstantQuery(db connection)
    {
        string tableName = "users";
        string query = "SELECT COUNT(*) FROM " + tableName;
        connection.execute(query);
        return query;
    }
}
