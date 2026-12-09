using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace KScript.Pages
{
    /// <summary>
    /// The request or response headers of one <see cref="LeanServer"/> connection, used again for each request. A
    /// request has a handful of headers, so they are kept in two arrays and looked through rather than hashed (ASP.NET's
    /// HeaderDictionary hashes every name, ignoring case, on every read and write). Names are compared by reference
    /// first: the server and ASP.NET use the same interned names for the usual headers. Content-Length is kept as a
    /// number, as it is read several times a request and written by the server itself.
    /// </summary>
    internal sealed class LeanHeaders : IHeaderDictionary
    {
        private const string LengthName = "Content-Length";

        private string[] names = new string[16];
        private StringValues[] values = new StringValues[16];
        private int count;

        // Content-Length: its text as given (null when set as a number, until it is read as text) and its value.
        private bool hasLength;
        private string lengthText;
        private long? length;

        public int Count => count + (hasLength ? 1 : 0);

        public bool IsReadOnly => false;

        public long? ContentLength
        {
            get => hasLength ? length : null;
            set
            {
                if (value is long v) ArgumentOutOfRangeException.ThrowIfNegative(v, nameof(value));
                hasLength = value != null;
                length = value;
                lengthText = null;
            }
        }

        /// <summary>Whether Content-Length is set as a number the server can write itself.</summary>
        internal bool LengthIsNumber => hasLength && lengthText == null && length != null;

        public StringValues this[string key]
        {
            get => TryGetValue(key, out StringValues value) ? value : StringValues.Empty;
            set
            {
                ArgumentNullException.ThrowIfNull(key);
                if (IsLength(key))
                {
                    SetLengthText(value);
                    return;
                }
                int at = Find(key);
                if (StringValues.IsNullOrEmpty(value))
                {
                    if (at >= 0) RemoveAt(at);
                    return;
                }
                if (at >= 0) values[at] = value;
                else Add(key, value);
            }
        }

        StringValues IDictionary<string, StringValues>.this[string key]
        {
            get => TryGetValue(key, out StringValues value) ? value : throw new KeyNotFoundException(key);
            set => this[key] = value;
        }

        public ICollection<string> Keys
        {
            get
            {
                var keys = new List<string>(Count);
                foreach (var header in this) keys.Add(header.Key);
                return keys;
            }
        }

        public ICollection<StringValues> Values
        {
            get
            {
                var list = new List<StringValues>(Count);
                foreach (var header in this) list.Add(header.Value);
                return list;
            }
        }

        /// <summary>Adds a header as it came in a request: a second line with the same name adds to its values.</summary>
        internal void Append(string name, string value)
        {
            if (IsLength(name))
            {
                SetLengthText(hasLength ? StringValues.Concat(LengthValues(), value) : new StringValues(value));
                return;
            }
            int at = Find(name);
            if (at >= 0) values[at] = StringValues.Concat(values[at], value);
            else Add(name, value);
        }

        public void Add(string key, StringValues value)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (ContainsKey(key)) throw new ArgumentException($"An item with the same key has already been added. Key: {key}", nameof(key));
            if (IsLength(key))
            {
                SetLengthText(value);
                return;
            }
            if (count == names.Length)
            {
                Array.Resize(ref names, count * 2);
                Array.Resize(ref values, count * 2);
            }
            names[count] = key;
            values[count] = value;
            count++;
        }

        public void Add(KeyValuePair<string, StringValues> item) => Add(item.Key, item.Value);

        public void Clear()
        {
            Array.Clear(names, 0, count);
            Array.Clear(values, 0, count);
            count = 0;
            hasLength = false;
            lengthText = null;
            length = null;
        }

        public bool Contains(KeyValuePair<string, StringValues> item) =>
            TryGetValue(item.Key, out StringValues value) && StringValues.Equals(value, item.Value);

        public bool ContainsKey(string key)
        {
            ArgumentNullException.ThrowIfNull(key);
            return IsLength(key) ? hasLength : Find(key) >= 0;
        }

        public void CopyTo(KeyValuePair<string, StringValues>[] array, int arrayIndex)
        {
            foreach (var header in this) array[arrayIndex++] = header;
        }

        public bool Remove(string key)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (IsLength(key))
            {
                bool had = hasLength;
                ContentLength = null;
                return had;
            }
            int at = Find(key);
            if (at < 0) return false;
            RemoveAt(at);
            return true;
        }

        public bool Remove(KeyValuePair<string, StringValues> item) => Contains(item) && Remove(item.Key);

        public bool TryGetValue(string key, out StringValues value)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (IsLength(key))
            {
                value = hasLength ? LengthValues() : StringValues.Empty;
                return hasLength;
            }
            int at = Find(key);
            value = at >= 0 ? values[at] : StringValues.Empty;
            return at >= 0;
        }

        public Enumerator GetEnumerator() => new Enumerator(this);

        IEnumerator<KeyValuePair<string, StringValues>> IEnumerable<KeyValuePair<string, StringValues>>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>The headers in the order they were added, then Content-Length.</summary>
        public struct Enumerator : IEnumerator<KeyValuePair<string, StringValues>>
        {
            private readonly LeanHeaders headers;
            private int at;

            internal Enumerator(LeanHeaders headers)
            {
                this.headers = headers;
                at = -1;
                Current = default;
            }

            public KeyValuePair<string, StringValues> Current { get; private set; }

            object IEnumerator.Current => Current;

            public bool MoveNext()
            {
                at++;
                if (at < headers.count)
                {
                    Current = new KeyValuePair<string, StringValues>(headers.names[at], headers.values[at]);
                    return true;
                }
                if (at == headers.count && headers.hasLength)
                {
                    Current = new KeyValuePair<string, StringValues>(LengthName, headers.LengthValues());
                    return true;
                }
                return false;
            }

            public void Reset() => at = -1;

            public void Dispose() { }
        }

        /// <summary>The header at <paramref name="at"/>, for the server writing a response (Content-Length aside).</summary>
        internal int Stored => count;

        internal string NameAt(int at) => names[at];

        internal StringValues ValueAt(int at) => values[at];

        private static bool IsLength(string key) =>
            (object)key == LengthName || key.Length == LengthName.Length && string.Equals(key, LengthName, StringComparison.OrdinalIgnoreCase);

        private int Find(string key)
        {
            string[] list = names;
            int n = count;
            for (int i = 0; i < n; i++)
                if ((object)list[i] == key) return i;
            for (int i = 0; i < n; i++)
            {
                string name = list[i];
                if (name.Length == key.Length && string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return -1;
        }

        private void RemoveAt(int at)
        {
            count--;
            Array.Copy(names, at + 1, names, at, count - at);
            Array.Copy(values, at + 1, values, at, count - at);
            names[count] = null;
            values[count] = default;
        }

        private StringValues LengthValues()
        {
            lengthText ??= length?.ToString(CultureInfo.InvariantCulture);
            return lengthText;
        }

        // As ASP.NET's HeaderDictionary: the text is kept as given, and ContentLength reads it as a number, or null
        // when it isn't one.
        private void SetLengthText(StringValues value)
        {
            if (StringValues.IsNullOrEmpty(value))
            {
                ContentLength = null;
                return;
            }
            hasLength = true;
            lengthText = value.ToString();
            length = value.Count == 1 && long.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) ? parsed : null;
        }
    }
}
