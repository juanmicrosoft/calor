public static class TextAccess
{
    extension(System.Uri uri)
    {
        public char this[System.Index position] => uri.Host[position];
    }
}

public interface IScale
{
    public static int Twice(int value) => value * 2;
}

public class Navigation
{
    public int CountUntilZero(int[][] rows)
    {
        int count = 0;
        outer: foreach (var row in rows)
        {
            foreach (var value in row)
            {
                if (value < 0) continue outer;
                if (value == 0) break outer;
                count++;
            }
        }
        return count;
    }
}
