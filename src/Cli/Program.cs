using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ZeroVault.Core;

namespace ZeroVault.Cli
{
    internal static class Program
    {
        private static readonly string[] Commands =
        {
            "help", "status", "list", "get", "add", "update", "delete",
            "backup", "list-backups", "restore", "recover", "reset-recovery"
        };

        private const string Usage =
            "ZERO VAULT CLI v2（零号区 only）\n" +
            "用法: zerovault <command> [options]\n" +
            "\n" +
            "  help | --help | -h                 显示帮助\n" +
            "  status                             显示零号区初始化/托管密钥/条目/备份状态\n" +
            "  list                               列出零号区条目摘要（不含密码/备注）\n" +
            "  get <id|title> [--id <id>]         获取单个条目完整信息（含密码）\n" +
            "  add [--json]                       从标准输入 JSON 新增条目\n" +
            "  update <id> [--json]               从标准输入 JSON 更新条目（仅提供的字段）\n" +
            "  delete <id> --yes                  删除条目（必须显式 --yes）\n" +
            "  backup                             手动备份零号区到 backupDir/zero/\n" +
            "  list-backups                       列出零号区备份元数据（不需要解锁）\n" +
            "  restore <备份文件名> --yes         恢复零号区备份（必须显式 --yes，恢复前自动安全快照）\n" +
            "  recover --code <恢复码|->         用恢复码重建 DPAPI 托管密钥并恢复零号区（- 表示从标准输入读取，避免进命令行历史）\n" +
            "  reset-recovery                     重置零号区恢复码（输出新恢复码，请立即妥善保存）\n" +
            "\n" +
            "零号区文件: vault-zero.json + agent-key.dpapi（DPAPI CurrentUser）\n" +
            "备份目录: <backupDir>/zero/（每区保留最新 3 份；不会触碰 self 区）\n" +
            "数据目录环境变量: ZERO_VAULT_DATA_DIR；备份目录优先级: ZERO_VAULT_BACKUP_DIR > settings.json 的 backupDir > 默认 Documents\\ZeroVault\\Backups";

        private static VaultException Validation(string message)
        {
            return new VaultException("VALIDATION_ERROR", message);
        }

        private static string ReadStdinText()
        {
            using (var stdin = Console.OpenStandardInput())
            using (var ms = new MemoryStream())
            {
                stdin.CopyTo(ms);
                var bytes = ms.ToArray();
                return new UTF8Encoding(false, false).GetString(bytes);
            }
        }

        private static JToken ParseJson(string text)
        {
            using (var sr = new StringReader(text))
            using (var reader = new JsonTextReader(sr))
            {
                reader.DateParseHandling = DateParseHandling.None;
                reader.FloatParseHandling = FloatParseHandling.Double;
                var token = JToken.ReadFrom(reader);
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.Comment) throw new JsonReaderException("Additional text");
                }
                return token;
            }
        }

        private static JObject ReadJsonStdin()
        {
            string text;
            try { text = ReadStdinText(); }
            catch { throw Validation("读取标准输入失败"); }
            if (text == null || text.Trim().Length == 0) throw Validation("缺少 JSON 输入（请通过标准输入传入）");
            JToken value;
            try { value = ParseJson(text); }
            catch
            {
                throw Validation("标准输入不是有效的 JSON");
            }
            var obj = value as JObject;
            if (obj == null) throw Validation("JSON 输入必须是对象");
            return obj;
        }

        private static string ReadRecoveryCodeStdin()
        {
            string text;
            try { text = ReadStdinText(); }
            catch { throw Validation("读取标准输入失败"); }
            if (text == null || text.Trim().Length == 0) throw Validation("标准输入缺少恢复码");
            return text.Trim();
        }

        private static void RequireNoArgs(string[] rest, string command)
        {
            if (rest.Length != 0) throw Validation(command + " 不接受额外参数");
        }

        private sealed class GetArgs
        {
            public string Query;
            public bool ById;
        }

        private static GetArgs ParseGetArgs(string[] rest)
        {
            bool byId = false;
            bool sawIdFlag = false;
            var positionals = new List<string>();
            for (int i = 0; i < rest.Length; i++)
            {
                var token = rest[i];
                if (token == "--id")
                {
                    if (sawIdFlag) throw Validation("get 的 --id 选项重复");
                    sawIdFlag = true;
                    byId = true;
                    if (i + 1 >= rest.Length) throw Validation("get 的 --id 选项缺少值");
                    var value = rest[i + 1];
                    if (string.IsNullOrEmpty(value)) throw Validation("get 的 --id 选项缺少值");
                    i++;
                    positionals.Add(value);
                }
                else if (token.StartsWith("--", StringComparison.Ordinal))
                {
                    throw Validation("get 不支持该选项");
                }
                else
                {
                    positionals.Add(token);
                }
            }
            if (positionals.Count != 1 || positionals[0].Length == 0)
            {
                throw Validation("get 需要且仅需要一个条目 ID 或标题");
            }
            return new GetArgs { Query = positionals[0], ById = byId };
        }

        private sealed class IdJsonArgs
        {
            public bool JsonFlag;
            public List<string> Positionals = new List<string>();
        }

        private static IdJsonArgs ParseIdAndJsonFlag(string[] rest, string command, int expectedPositionals)
        {
            var result = new IdJsonArgs();
            foreach (var token in rest)
            {
                if (token == "--json")
                {
                    result.JsonFlag = true;
                }
                else if (token.StartsWith("--", StringComparison.Ordinal))
                {
                    throw Validation(command + " 不支持该选项");
                }
                else
                {
                    result.Positionals.Add(token);
                }
            }
            if (result.Positionals.Count != expectedPositionals)
            {
                throw Validation(expectedPositionals == 0
                    ? command + " 不接受位置参数"
                    : command + " 需要且仅需要一个条目 ID");
            }
            if (expectedPositionals == 1 && result.Positionals[0].Length == 0)
            {
                throw Validation(command + " 需要且仅需要一个条目 ID");
            }
            return result;
        }

        private static string ParseIdAndYes(string[] rest, string command)
        {
            bool yes = false;
            var positionals = new List<string>();
            foreach (var token in rest)
            {
                if (token == "--yes") yes = true;
                else if (token.StartsWith("--", StringComparison.Ordinal)) throw Validation(command + " 不支持该选项");
                else positionals.Add(token);
            }
            if (positionals.Count != 1 || positionals[0].Length == 0)
            {
                throw Validation(command + " 需要且仅需要一个条目 ID");
            }
            if (!yes) throw Validation(command + " 是破坏性操作，需要显式传入 --yes");
            return positionals[0];
        }

        private static string ParseRestoreArgs(string[] rest)
        {
            bool yes = false;
            var positionals = new List<string>();
            foreach (var token in rest)
            {
                if (token == "--yes") yes = true;
                else if (token.StartsWith("--", StringComparison.Ordinal)) throw Validation("restore 不支持该选项");
                else positionals.Add(token);
            }
            if (positionals.Count != 1 || positionals[0].Length == 0)
            {
                throw Validation("restore 需要且仅需要一个备份文件名");
            }
            if (!yes) throw Validation("restore 是破坏性操作，需要显式传入 --yes");
            return positionals[0];
        }

        private static string ParseRecoverArgs(string[] rest)
        {
            string code = null;
            bool sawCode = false;
            for (int i = 0; i < rest.Length; i++)
            {
                var token = rest[i];
                if (token == "--code")
                {
                    if (sawCode) throw Validation("recover 的 --code 选项重复");
                    sawCode = true;
                    if (i + 1 >= rest.Length) throw Validation("recover 需要 --code <恢复码>");
                    var value = rest[i + 1];
                    if (string.IsNullOrEmpty(value)) throw Validation("recover 需要 --code <恢复码>");
                    code = value;
                    i++;
                }
                else
                {
                    throw Validation("recover 仅支持 --code <恢复码>");
                }
            }
            if (!sawCode || code == null) throw Validation("recover 需要 --code <恢复码>");
            return code;
        }

        private static AgentVault CreateVault()
        {
            var backupEnv = Environment.GetEnvironmentVariable("ZERO_VAULT_BACKUP_DIR");
            return new AgentVault(null, backupEnv, "4.0.1", 600000);
        }

        private static JToken Dispatch(string[] args)
        {
            var command = args.Length == 0 ? "help" : args[0];
            var rest = new string[Math.Max(0, args.Length - 1)];
            if (args.Length > 1) Array.Copy(args, 1, rest, 0, args.Length - 1);

            if (command == "help" || command == "--help" || command == "-h")
            {
                RequireNoArgs(rest, "help");
                var o = new JObject();
                o["usage"] = Usage;
                o["commands"] = new JArray(Commands);
                return o;
            }
            bool known = false;
            foreach (var c in Commands) if (c == command) { known = true; break; }
            if (!known) throw Validation("未知命令，请运行 zerovault help 查看用法");

            if (command == "status")
            {
                RequireNoArgs(rest, "status");
                using (var vault = CreateVault()) return vault.GetStatus();
            }
            if (command == "list-backups")
            {
                RequireNoArgs(rest, "list-backups");
                using (var vault = CreateVault()) return vault.ListBackups();
            }
            if (command == "recover")
            {
                var rawCode = ParseRecoverArgs(rest);
                var code = rawCode == "-" ? ReadRecoveryCodeStdin() : rawCode;
                using (var vault = CreateVault()) return vault.Recover(code);
            }
            if (command == "list")
            {
                RequireNoArgs(rest, "list");
                using (var vault = CreateVault()) return vault.ListEntries();
            }
            if (command == "get")
            {
                var ga = ParseGetArgs(rest);
                using (var vault = CreateVault()) return vault.GetEntry(ga.Query, ga.ById);
            }
            if (command == "add")
            {
                ParseIdAndJsonFlag(rest, "add", 0);
                var payload = ReadJsonStdin();
                using (var vault = CreateVault()) return vault.Add(payload);
            }
            if (command == "update")
            {
                var ua = ParseIdAndJsonFlag(rest, "update", 1);
                var payload = ReadJsonStdin();
                using (var vault = CreateVault()) return vault.Update(ua.Positionals[0], payload);
            }
            if (command == "delete")
            {
                var id = ParseIdAndYes(rest, "delete");
                using (var vault = CreateVault()) return vault.Delete(id);
            }
            if (command == "backup")
            {
                RequireNoArgs(rest, "backup");
                using (var vault = CreateVault()) return vault.Backup();
            }
            if (command == "restore")
            {
                var fileName = ParseRestoreArgs(rest);
                using (var vault = CreateVault()) return vault.Restore(fileName);
            }
            if (command == "reset-recovery")
            {
                RequireNoArgs(rest, "reset-recovery");
                using (var vault = CreateVault()) return vault.ResetRecovery();
            }
            throw Validation("未知命令，请运行 zerovault help 查看用法");
        }

        private static int Main(string[] args)
        {
            string response;
            int exitCode = 0;
            try
            {
                JToken data;
                try
                {
                    data = Dispatch(args);
                }
                catch (VaultException)
                {
                    throw;
                }
                catch (Exception)
                {
                    throw new VaultException("INTERNAL_ERROR");
                }
                var ok = new JObject();
                ok["ok"] = true;
                ok["data"] = data;
                response = ok.ToString(Formatting.None);
            }
            catch (Exception ex)
            {
                var vex = ex as VaultException;
                var resp = new JObject();
                resp["ok"] = false;
                var error = new JObject();
                error["code"] = vex != null ? vex.Code : "INTERNAL_ERROR";
                error["message"] = vex != null ? vex.Message : VaultException.MessageOf("INTERNAL_ERROR");
                resp["error"] = error;
                response = resp.ToString(Formatting.None);
                exitCode = 1;
            }
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(response + "\n");
                using (var stdout = Console.OpenStandardOutput())
                {
                    stdout.Write(bytes, 0, bytes.Length);
                    stdout.Flush();
                }
            }
            catch
            {
                exitCode = 1;
            }
            return exitCode;
        }
    }
}
