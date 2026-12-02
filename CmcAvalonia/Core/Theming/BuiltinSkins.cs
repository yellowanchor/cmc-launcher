using System;
using System.Collections.Generic;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Theming;

/// <summary>
/// 内置 Steve / Alex 皮肤（Mojang 默认皮肤的 64×64 PNG，base64 常量）。
///
/// 两张图是从旧 Electron 版 <c>src/main/core/builtinSkins.ts</c> 原样复制的常量，
/// 不联网下载，离线环境也能用。选中态靠「回读文件字节和这里比 equals」判断，
/// 所以自定义皮肤不会被误认成内置皮肤。
/// </summary>
public static class BuiltinSkins
{
    public const string Steve = "steve";
    public const string Alex = "alex";

    private const string SteveBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAYAAACqaXHeAAAEc0lEQVR42u1aPWsVQRR9oIIEBBUE"
        + "EbRKJGijxBAMmKcphMROSZEmCDZBOwvFNEFskkoLrdLGxiaFhU1+Qv7Tmru+s5w9e2fnfSa7zxk4"
        + "zO7s3X3vnLn3zuzOdDqRcv/OlcywMHst42Ocf371uBadthcQ7t67kfGxCvDhxUIJUyUAE9b622a3"
        + "Qh6wa1PjAez6fP5fCMCxr6FgJEMhMBUCcI+zNxh5A4hq8rO2r1sr0yGA5gCGkTTCoXpqcgD3PHsE"
        + "yK7NXS0B7a2JcSY5e/NyZcyHywMsAt+jIaNzCLazulFZHn/QACJ8zOS1xn2hiROSJz/f2hoX495k"
        + "5+DNWvb701b258u7vP71fjNvezR3PfPux7nmDRYZbY3wAHVf7kkjaoSNOMgDds0jFQoJLzQaN9HB"
        + "7M7IGQkjauXlk/2CtB1bsXOzsTa7x3sWh4cK1AgBtIdAiIEef/v0QQ72AAZIeUmVPYLPz10A/BGr"
        + "0fMYw7+/XikmNDa0fVxdzLF6e6ZkgyEPnsDPVAH0/NwFwKyNyasIVhtpEwE1SEMgvhfP45nh3Vsz"
        + "JTT2bXH54X7GWFpayjE/P58j+oCTkyI8WFhrs2v6fEX0+UdHWYHDw1KI5r8xbgFAHEL0IwCTZxEm"
        + "IQDno7G8fI3DAyYtwMzxcUWARnnAREPglLQXAkN7wLPFg8xgP2718+WfBdCGGuDrF3/8KIF7hodR"
        + "/PGQvaHUzkSJcAG07e6Woff0IwDU70cAvm6wP3tpby9HQahHFG6p7Z59iaS2hchDgO3tf4AAbNev"
        + "AB5B9Q5PACNyYWcnhx0XP9yrtU3tVQQVq0KIBMmvewLwPZMQgI9BBogRUnuN6dL9dk1dXAHyLAJj"
        + "UAE0JFQETVpKqNTjIgD3vidAJfZ7SQ5AQuXaA98zlAfosQrC5+rShQCU9FiAuhDwvEffPrnm7K/v"
        + "LX0Pi7EY7ycHMNSFuVfV1rPXez1SLIQnQGn06XcYHFYAzeq5B6hLyzDH9q4AZO8JoG+jHBIDe4C6"
        + "tybAurxgACEmB+KeN3h23lAHG8/tQ6/jQwmwvr6eGWIzNNgpdGKjYmiSq0yEhDSTN6jbx0QYWACb"
        + "3na73RKpjY2NClGzUVs7Do0Q7DkQAsTUhsOHbcwTQwJovGsOGEgAwAgpQRD37Oy4bqrMIwl6NJRT"
        + "WCxu14wfSoA6/MGmk0oqqaSSSiqptLbYB9AQKl+KerPOkk0qqaSSSiqppJLKWZWRF1dlBUi/ArVO"
        + "gIGX10UAXl0ey/J3WzwAU92xr/+3ygNOj9kDGhkCof0F3rqit/gaXN8PLYcPuv5/1gJ4JEP7DwzB"
        + "5e06EQZZ/z9rAfA9P7TEHhPA3R3ChFWQNniACsB20fX9GCLfA6LfE8YhwCj7C0Lr+6EFD10LbIQH"
        + "hBZOQ7tM2F5XeOr2AnhoZQgw6tb4Y/sCGilAKAmG9hd4rl63H6BxHuCtBnvzgVCYeDFe1/ONE2DU"
        + "/QUx8rE8cO4CjLq/ILa+H8sHjRBglP0FoSFPk11of8Co//8veys80xX2vS8AAAAASUVORK5CYII=";

    private const string AlexBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAYAAACqaXHeAAAEsElEQVR42u1aPYsUQRS8XyHmCh4o"
        + "Fy4HgouJoWcguIiReJHioSAIGqiIgSiCiBgbCSZqIiJoYmBoYGSgkdEFBv6A8Wq0jpq6N597t/YM"
        + "01BMT/fM7Fa915+vl5Zq0s+H02zz2TTD9fvtlcKVQD3LmMcVWOp7IhEC5AgvH7QAv1/McjjhMg9h"
        + "We8FIKEyC2u5isC6QXgAra9ewHyZOBRjMB5AgiTH+x+fnmdf3z4q9A2sH4wHaD+g7g5AAAJCEBRj"
        + "EB6gbu8dIslvfnlVAMt7QVBdO7KyEmcd89oc+JyPDupF/nvJWDgi6WSdnJa7Z/h3XQC+m1QvX2c1"
        + "bfNOPOorouajwiQhgFvNrVwQYatt//r2cbudRyK4i7vAKkoSnaS34x1W3iKKdOD8wZw8gDwSRYis"
        + "HPUhnCNQjCQEcCtrj07CVaBQTfoQEFaRkvGAwpS2ivz713/x716HPJLk7JDfjKyvv5eEB9AanMT4"
        + "uB6JoWO9T4N9UeTrB51dJjcvuPLycqaYTCY5lpeXc9S9/+DD/ezeu7s75ggk7t93NPk+ocbYMwFI"
        + "nEI0FQDwhRLA7547eqiArgKAPLx21wXgH+vqAbfunC2sCShCRF5FSMID9E918QCQ18WRNofdFmBu"
        + "D4C1+MEbb65nF44fya6enGQ3zxzL8wQ9g+5N6B9S62sniT+Isrr2r8B/ib4f/V5U3lgAkMOPkfyl"
        + "Eys5eQB5FQGgtXhP4QD+oSdPLxaGSeQjAfBOHXEXmnktd4Pg2lgAWBtEAVqe5HFFmQrgz6kA/PO4"
        + "UgQnr6T9PZJ88vnx9pV5vY/K/N3GApCIElXyFCMSiQIoGVqAIjh51um9EvYr3u+CxgKom6v7UwD1"
        + "EADur/dKJiLhZFWAyIpqZcA3WnzDxcH6xgLMZrOMUBcncZTpM8D6+noO5NWNnUDuBVtXbZsuSvS8"
        + "fqdsDeJC+Ky1sQAkQ0IkGBGOoITcmk5IBSC0nvdaXrUQowDRlL2VBzipjY2NkCyenU6n2draWg7k"
        + "fRQgAfYNTkj7DB1+9b2FCuCE3MW9Hld6BvL7V/dt4/Dp5R29PQmTGJ7Rd1QMv6KuTgBtCp09QAlV"
        + "EeYzeq8jAPIg6CQpDgXS571egfIm5NUTWgtAskqKTcCJu0CADnva0/ukRZ8rm73pMOrz/bKleJkI"
        + "jQXA/B6kSMzbPEkDXA/ovc7QSA4jx7VTqwWgLJrVaV8QoUn7n2sUGNOYxjSmRe08R7FDB+sGJ4LH"
        + "C6LAzCCJa/xxsASbWL/riTHsKTjq9gLwTHIeMPaEYxrTmMY0pjENP2mYq0twFXMGbob0coNj3gMW"
        + "XCtAAARVW29x/e/kIe+2HsA1Q289wAVo6wEQgE2gFx7g4XOAccWy8Hq0EcpzRdoHlCGpVWWZABpc"
        + "9SCreojuFKsA0RmBTvH/RQrAwKpHmSMwHN/mHECn+P9ep7KzA+r+fqZAn5k3/l+1J1C1l7BnAjhZ"
        + "P3jhqIrxV50NSMYD5jlfgKhTVYy/KiqUjABRKK3p+QLUlQU365CUBzipNucLei9AFE5vc76gycHs"
        + "5D2gzfkCR9Tp9aoPaHu+wBGd/KoSIblRoOp8AXv6qvMFUZx/kR7wBwN2pZmFcEBPAAAAAElFTkSu"
        + "QmCC";

    /// <summary>按名字取皮肤字节；未知名字回落到 Steve。</summary>
    public static byte[] Bytes(string preset) => preset switch
    {
        Alex => Convert.FromBase64String(AlexBase64),
        _ => Convert.FromBase64String(SteveBase64)
    };

    /// <summary>回读出来的字节属于哪个内置皮肤（不是内置皮肤返回 null）。</summary>
    public static string? PresetOf(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return null;
        var steve = Convert.FromBase64String(SteveBase64);
        if (Same(bytes, steve)) return Steve;
        var alex = Convert.FromBase64String(AlexBase64);
        return Same(bytes, alex) ? Alex : null;
    }

    /// <summary>随机挑一个内置皮肤（旧版在 Steve / Alex 里随机）。</summary>
    public static string PickRandom()
    {
        var bytes = new byte[1];
        Random.Shared.NextBytes(bytes);
        return (bytes[0] & 1) == 0 ? Steve : Alex;
    }

    private static bool Same(byte[] left, byte[] right)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i += 1)
        {
            if (left[i] != right[i]) return false;
        }
        return true;
    }
}
