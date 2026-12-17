namespace RecordValues
{
    public class PrecisionScaleValidator<T>
    {
        private record struct Info(int Scale, int Precision);

        public int GetScale(int precision)
        {
            var info = new Info(2, precision);
            return info.Scale;
        }
    }
}
