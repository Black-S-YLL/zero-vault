using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace ZeroVault.Core
{
    internal sealed class EntryInfo
    {
        public string Id;
        public string Title;
        public string Username;
        public string Password;
        public string Url;
        public string Notes;
        public string CreatedAt;
        public string UpdatedAt;

        public EntryInfo Clone()
        {
            return (EntryInfo)MemberwiseClone();
        }

        /// <summary>明文 payload 与写入 API 的字段顺序：id,title,username,password,url,notes,createdAt,updatedAt。</summary>
        public JObject ToJObject()
        {
            var o = new JObject();
            o["id"] = Id;
            o["title"] = Title;
            o["username"] = Username;
            o["password"] = Password;
            o["url"] = Url;
            o["notes"] = Notes;
            o["createdAt"] = CreatedAt;
            o["updatedAt"] = UpdatedAt;
            return o;
        }

        /// <summary>CLI 摘要：id,title,username,url,createdAt,updatedAt（不含密码/备注）。</summary>
        public JObject ToSummary()
        {
            var o = new JObject();
            o["id"] = Id;
            o["title"] = Title;
            o["username"] = Username;
            o["url"] = Url;
            o["createdAt"] = CreatedAt;
            o["updatedAt"] = UpdatedAt;
            return o;
        }
    }

    internal sealed class VaultData
    {
        public List<EntryInfo> Entries = new List<EntryInfo>();
        public string UpdatedAt;

        public VaultData Clone()
        {
            var copy = new VaultData { UpdatedAt = UpdatedAt, Entries = new List<EntryInfo>(Entries.Count) };
            foreach (var e in Entries) copy.Entries.Add(e.Clone());
            return copy;
        }

        public JObject ToStateJObject()
        {
            var o = new JObject();
            var arr = new JArray();
            foreach (var e in Entries) arr.Add(e.ToJObject());
            o["entries"] = arr;
            o["updatedAt"] = UpdatedAt == null ? JValue.CreateNull() : new JValue(UpdatedAt);
            return o;
        }
    }

    internal sealed class VaultFileInfo
    {
        public JObject Raw;
        public string Category;
        public string UpdatedAt;
        public JObject KeyProtection;
        public JObject Recovery;
        public byte[] Nonce;
        public byte[] Ciphertext;
    }

    internal sealed class ZoneBackupRecord
    {
        public string Id;
        public string Category;
        public string FileName;
        public string FilePath;
        public string CreatedAt;
        public long SizeBytes;
        public JObject Backup;
    }

    internal sealed class BackupMeta
    {
        public string Id;
        public string Category;
        public string FileName;
        public string FilePath; // list 元数据不含 filePath（仅在写出后返回）
        public string CreatedAt;
        public long SizeBytes;
        public bool IncludeFilePath;

        public JObject ToJObject()
        {
            var o = new JObject();
            o["id"] = Id;
            o["category"] = Category;
            o["fileName"] = FileName;
            if (IncludeFilePath) o["filePath"] = FilePath;
            o["createdAt"] = CreatedAt;
            o["sizeBytes"] = SizeBytes;
            o["kind"] = "zone";
            return o;
        }
    }
}
