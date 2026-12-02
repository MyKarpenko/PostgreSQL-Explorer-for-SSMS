using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SsmsPgExplorer.Admin
{
    internal static class Privileges
    {
        public static readonly string[] Table = { "SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER" };
        public static readonly string[] Sequence = { "USAGE", "SELECT", "UPDATE" };
        public static readonly string[] Schema = { "USAGE", "CREATE" };
        public static readonly string[] Database = { "CONNECT", "CREATE", "TEMPORARY" };
        public static readonly string[] Function = { "EXECUTE" };
        public static readonly string[] Type = { "USAGE" };

        /// <summary>Every privilege column, in grid order.</summary>
        public static readonly string[] All = { "SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER", "USAGE", "CREATE", "CONNECT", "TEMPORARY", "EXECUTE" };

        public static string[] For(string kind)
        {
            switch (kind)
            {
                case "TABLE": case "TABLES": return Table;
                case "SEQUENCE": case "SEQUENCES": return Sequence;
                case "SCHEMA": case "SCHEMAS": return Schema;
                case "DATABASE": return Database;
                case "FUNCTION": case "PROCEDURE": case "FUNCTIONS": case "ROUTINES": return Function;
                case "TYPE": case "TYPES": case "DOMAIN": return Type;
                default: return new string[0];
            }
        }

        /// <summary>pg_default_acl.defaclobjtype -> ALTER DEFAULT PRIVILEGES object class.</summary>
        public static string DefaultAclKind(string objtype)
        {
            switch (objtype)
            {
                case "r": return "TABLES";
                case "S": return "SEQUENCES";
                case "f": return "FUNCTIONS";
                case "T": return "TYPES";
                case "n": return "SCHEMAS";
                default: return objtype;
            }
        }

        public static HashSet<string> Split(string csv) =>
            new HashSet<string>((csv ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()), StringComparer.Ordinal);

        /// <summary>
        /// SCRAM-SHA-256 verifier in the format PostgreSQL stores (RFC 5802 / 7677), so CREATE/ALTER ROLE ... PASSWORD
        /// never carries the plain password to the server, its logs or pg_stat_statements.
        /// </summary>
        public static string ScramVerifier(string password, int iterations = 4096)
        {
            var salt = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
            // PostgreSQL applies SASLprep; NFKC covers the common cases and is the identity for ASCII.
            var pw = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC));
            byte[] salted;
            using (var kdf = new Rfc2898DeriveBytes(pw, salt, iterations, HashAlgorithmName.SHA256)) salted = kdf.GetBytes(32);
            byte[] clientKey, serverKey, storedKey;
            using (var h = new HMACSHA256(salted))
            {
                clientKey = h.ComputeHash(Encoding.ASCII.GetBytes("Client Key"));
                serverKey = h.ComputeHash(Encoding.ASCII.GetBytes("Server Key"));
            }
            using (var sha = SHA256.Create()) storedKey = sha.ComputeHash(clientKey);
            return $"SCRAM-SHA-256${iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(storedKey)}:{Convert.ToBase64String(serverKey)}";
        }
    }
}
