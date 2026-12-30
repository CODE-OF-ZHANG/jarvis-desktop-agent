using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace DesktopAssistant
{
    // The wire format matches IslandControlClient's five focus operations only.
    internal sealed class FocusPipe : IDisposable
    {
        [DllImport("kernel32.dll")]
        private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

        private readonly string name;
        private readonly LocalFocusTimer timer;
        private readonly object gate = new object();
        private readonly PipeSecurity security = new PipeSecurity();
        private readonly uint session = (uint)Process.GetCurrentProcess().SessionId;
        private NamedPipeServerStream active;
        private Task listener;
        private bool disposed;

        internal static string Name(string dataDirectory)
        {
            string path = Path.GetFullPath(dataDirectory).TrimEnd('\\', '/').ToUpperInvariant();
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            using (SHA256 sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(identity.User.Value + "|" + path));
                return "DesktopAssistant.Focus.v1." + Process.GetCurrentProcess().SessionId + "." +
                    BitConverter.ToString(digest, 0, 16).Replace("-", "");
            }
        }

        internal FocusPipe(string dataDirectory, LocalFocusTimer timer)
        {
            name = Name(dataDirectory);
            this.timer = timer;
            security.SetAccessRuleProtection(true, false);
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
        }

        private NamedPipeServerStream Open()
        {
            return new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 1024, 1024, security);
        }

        internal void Start()
        {
            lock (gate)
            {
                if (listener != null || disposed) return;
                active = Open();
                timer.Activate();
                listener = Listen();
            }
        }

        private async Task Listen()
        {
            while (true)
            {
                try
                {
                    using (var pipe = active)
                    {
                        await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                        uint client;
                        if (GetNamedPipeClientSessionId(pipe.SafePipeHandle, out client) && client == session)
                            Serve(pipe);
                    }
                }
                catch (IOException) { }
                catch (AggregateException) { } // disconnected during ReadAsync
                catch (ObjectDisposedException) { return; }
                lock (gate)
                {
                    if (disposed) return;
                    active = Open();
                }
            }
        }

        private void Serve(NamedPipeServerStream pipe)
        {
            // One short line per connection. Limit bytes before parsing and hold no
            // unbounded reader or thread when a client stalls mid-message.
            byte[] buffer = new byte[512];
            int length = 0;
            var elapsed = Stopwatch.StartNew();
            while (length < buffer.Length)
            {
                var read = pipe.ReadAsync(buffer, length, buffer.Length - length);
                if (!read.Wait(Math.Max(0, 800 - (int)elapsed.ElapsedMilliseconds)) || read.Result == 0) return;
                length += read.Result;
                if (buffer[length - 1] != '\n') continue;
                var json = new JavaScriptSerializer { MaxJsonLength = 1024, RecursionLimit = 4 };
                IslandPipeResponse result = Parse(json, Encoding.UTF8.GetString(buffer, 0, length));
                byte[] answer = Encoding.UTF8.GetBytes(json.Serialize(new { ok = result.Ok, error = result.Error, data = result.Data }) + "\n");
                pipe.Write(answer, 0, answer.Length);
                return;
            }
        }

        private IslandPipeResponse Parse(JavaScriptSerializer json, string line)
        {
            var invalid = IslandPipeResponse.Fail("invalid_request");
            Dictionary<string, object> request;
            try { request = json.DeserializeObject(line) as Dictionary<string, object>; }
            catch { return invalid; }
            object version, id, op, minutes;
            if (request == null || !request.TryGetValue("v", out version) || !Object.Equals(version, 1) ||
                !request.TryGetValue("id", out id) || !(id is string) ||
                !request.TryGetValue("op", out op) || !(op is string)) return invalid;
            if ((string)op == "focus.start")
            {
                if (request.Count != 4 || !request.TryGetValue("minutes", out minutes) || !(minutes is int)) return invalid;
                return timer.Request("focus.start", (int)minutes);
            }
            if (request.Count != 3) return invalid;
            switch ((string)op)
            {
                case "focus.getState":
                case "focus.pause":
                case "focus.resume":
                case "focus.reset":
                    return timer.Request((string)op, 0);
                default: return invalid;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                if (active != null) active.Dispose();
            }
        }
    }
}
