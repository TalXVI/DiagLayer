using System;
using System.Linq;
using System.Text;

namespace DiagLayer
{
    // Turns a column enum into snake_case TSV headers so column order only lives in one place
    internal static class TsvColumns
    {
        internal static string Header<TColumn>()
            where TColumn : struct, Enum => string.Join("\t", Enum.GetNames(typeof(TColumn)).Select(SnakeCase));

        internal static int Count<TColumn>()
            where TColumn : struct, Enum => Enum.GetNames(typeof(TColumn)).Length;

        private static string SnakeCase(string name)
        {
            var snake = new StringBuilder(name.Length + 4);
            foreach (char letter in name)
            {
                if (char.IsUpper(letter) && snake.Length > 0)
                    snake.Append('_');

                snake.Append(char.ToLowerInvariant(letter));
            }

            return snake.ToString();
        }
    }
}
