namespace RareSpc
{
    public static class Extensions
    {
        public static bool GetFlag(this byte value, int bitIndex) => (value & (1 << bitIndex)) != 0;

        public static byte SetFlag(this byte value, int bitIndex) => (byte)(value | (1 << bitIndex));

        public static byte ClearFlag(this byte value, int bitIndex) => (byte)(value & ~(1 << bitIndex));
    }
}