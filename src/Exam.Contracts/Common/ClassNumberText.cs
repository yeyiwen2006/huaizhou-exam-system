namespace Exam.Contracts.Common;

public static class ClassNumberText
{
    // 班级按数字含义比较，准考证号仍是原始文本。全零班级保留一个 0。
    public static string Normalize(string value)
    {
        if (string.IsNullOrEmpty(value) || value[0] != '0' || !value.All(char.IsAsciiDigit))
            return value;
        var first = 0;
        while (first < value.Length - 1 && value[first] == '0') first++;
        return value[first..];
    }
}
