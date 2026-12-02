using System;
using System.Collections.Generic;

namespace Multiplayer.Client
{
    internal static partial class FactionRepeater
    {
        internal static bool Execute<TData, TState>(
            IDictionary<int, TData> factionIdToData,
            int spectatorId,
            TState state,
            Action<TState, int> pushFaction,
            Action<TState> popFaction,
            Action<TData> dataProcessor,
            Action<int, Exception> onError,
            ref bool ignore)
        {
            if (ignore) return true;

            ignore = true;
            try
            {
                foreach (var (id, data) in factionIdToData)
                {
                    if (id == spectatorId)
                        continue;

                    bool pushed = false;
                    try
                    {
                        pushFaction(state, id);
                        pushed = true;
                        dataProcessor(data);
                    }
                    catch (Exception e)
                    {
                        onError(id, e);
                    }
                    finally
                    {
                        if (pushed)
                            popFaction(state);
                    }
                }
            }
            finally
            {
                ignore = false;
            }

            return false;
        }
    }
}
