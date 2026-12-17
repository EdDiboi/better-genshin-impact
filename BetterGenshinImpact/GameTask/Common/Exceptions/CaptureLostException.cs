using System;
using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.Common.Exceptions;

/// <summary>
/// 多次重试后仍然截不到游戏画面（例如显示器关闭或断开、游戏最小化、截图会话中断）
/// </summary>
public sealed class CaptureLostException : Exception
{
    /// <summary>
    /// 截图失败的提示文本，与原先抛出的普通异常保持一致
    /// </summary>
    public const string DefaultMessage = "尝试多次后,截图失败!";

    public CaptureLostException() : base(DefaultMessage)
    {
    }

    public CaptureLostException(Exception? innerException) : base(DefaultMessage, innerException)
    {
    }

    /// <summary>
    /// 判断异常链（含 InnerException 与 AggregateException 的全部内部异常）中是否存在截图丢失。
    /// 脚本引擎可能只保留原异常的文本，因此也按提示文本匹配
    /// </summary>
    public static bool IsInChain(Exception? exception)
    {
        if (exception == null)
        {
            return false;
        }

        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(exception);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            if (current is CaptureLostException || current.Message.Contains(DefaultMessage, StringComparison.Ordinal))
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    pending.Push(inner);
                }
            }
            else if (current.InnerException != null)
            {
                pending.Push(current.InnerException);
            }
        }

        return false;
    }
}
