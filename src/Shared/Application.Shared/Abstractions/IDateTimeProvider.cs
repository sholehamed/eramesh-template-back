using System;
using System.Collections.Generic;
using System.Text;

namespace Application.Shared.Abstractions
{
    public interface IDateTimeProvider
    {
        DateTime UtcNow { get; }

    }
}
