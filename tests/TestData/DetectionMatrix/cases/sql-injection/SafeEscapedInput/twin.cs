// C# twin of sql-injection/SafeEscapedInput: the same control flow, types and API calls as the Calor function.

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
    public static string SafeEscapedInput(string user_input, db connection)
    {
        string escaped = SqlEscaping.Escape(user_input);
        string query = "SELECT * FROM users WHERE name = '" + escaped;
        query += "'";
        connection.execute(query);
        return query;
    }
}
