// C# twin of sql-injection/VulnerableQuery: the same control flow, types and API calls as the Calor function.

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
    public static string VulnerableQuery(string user_input, db connection)
    {
        string query = "SELECT * FROM users WHERE name = '" + user_input;
        query += "'";
        connection.execute(query);
        return query;
    }
}
