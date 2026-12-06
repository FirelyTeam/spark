/* 
 * Copyright (c) 2014-2018, Firely <info@fire.ly>
 * Copyright (c) 2017-2025, Incendi <info@incendi.no>
 * 
 * SPDX-License-Identifier: BSD-3-Clause
 */

using System;
using System.Collections.Generic;

namespace Spark.Engine.Service;

public class Mapper<TKey, TValue>
{
    private readonly Dictionary<TKey, TValue> _mapping = new Dictionary<TKey, TValue>();

    public Mapper() { }

    public void Clear()
    {
        _mapping.Clear();
    }

    public TValue TryGet(TKey key)
    {
        if (_mapping.TryGetValue(key, out TValue value))
        {
            return value;
        }
        else
        {
            return default;
        }
    }

    public bool Exists(TKey key)
    {
        return _mapping.ContainsKey(key);
    }

    public TValue Remap(TKey key, TValue value)
    {
        _mapping[key] = value;
        return value;
    }

    public void Merge(Mapper<TKey, TValue> mapper)
    {
        foreach (KeyValuePair<TKey, TValue> keyValuePair in mapper._mapping)
        {
            if (!_mapping.TryGetValue(keyValuePair.Key, out TValue existing))
            {
                _mapping.Add(keyValuePair.Key, keyValuePair.Value);
            }
            else if (!existing.Equals(keyValuePair.Value))
            {
                throw new InvalidOperationException("Incompatible mappings");
            }
        }
    }
}
