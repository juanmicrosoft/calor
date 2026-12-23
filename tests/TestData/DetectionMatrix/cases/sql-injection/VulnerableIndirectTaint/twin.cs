// C# twin of sql-injection/VulnerableIndirectTaint: the same control flow, types and API calls as the Calor function.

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
    public static string VulnerableIndirectTaint(string user_input, db connection)
    {
        string name = user_input;
        string search = name;
        string query = "SELECT * FROM users WHERE name LIKE '%" + search;
        query += "%'";
        connection.query(query);
        return query;
    }
}
