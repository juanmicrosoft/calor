// C# twin of sql-injection/VulnerableMultipleConcatenation: the same control flow, types and API calls as the Calor function.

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
    public static string VulnerableMultipleConcatenation(string user_input, string user_data, db connection)
    {
        string query = "INSERT INTO users (name, email) VALUES ('";
        query += user_input;
        query += "', '";
        query += user_data;
        query += "')";
        connection.execute(query);
        return query;
    }
}
