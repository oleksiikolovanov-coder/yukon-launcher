using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace YukonRPLauncher
{
    public sealed class MtaQueryResult
    {
        public bool Online;
        public int Players;
        public int MaxPlayers;
        public string ServerName;
    }

    /// <summary>
    /// Queries a live MTA:SA server via the standard ASE UDP protocol (gamePort + 123).
    /// Runs asynchronously so the launcher UI never stalls even if a server is offline.
    /// </summary>
    public static class MtaServerQuery
    {
        public static Task<MtaQueryResult> QueryAsync(string ip, int gamePort, int timeoutMs = 2500)
        {
            return Task.Run(() => QuerySync(ip, gamePort, timeoutMs));
        }

        private static MtaQueryResult QuerySync(string ip, int gamePort, int timeoutMs)
        {
            var res = new MtaQueryResult();
            if (string.IsNullOrWhiteSpace(ip) || gamePort <= 0)
                return res;

            // 1. Primary probe: YukonRP Unity Sync Server (TCP port 22003)
            try
            {
                using (var tcp = new TcpClient())
                {
                    IAsyncResult ar = tcp.BeginConnect(ip, gamePort, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(timeoutMs) && tcp.Connected)
                    {
                        tcp.EndConnect(ar);
                        res.Online = true;
                        res.ServerName = "YukonRP Unity";
                        res.Players = 0;
                        res.MaxPlayers = 100;
                        return res;
                    }
                }
            }
            catch { }

            // 2. Legacy fallback: MTA:SA ASE UDP protocol (gamePort + 123)
            try
            {
                using (var udp = new UdpClient())
                {
                    udp.Client.SendTimeout = timeoutMs;
                    udp.Client.ReceiveTimeout = timeoutMs;
                    udp.Connect(ip, gamePort + 123);

                    byte[] req = new byte[] { (byte)'s' };
                    udp.Send(req, req.Length);

                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = udp.Receive(ref remote);

                    // ASE response starts with "EYE1", followed by length-prefixed UTF-8 fields:
                    // [0]=game, [1]=port, [2]=serverName, [3]=gametype, [4]=map, [5]=version,
                    // [6]=passworded, [7]=players, [8]=maxPlayers
                    if (data != null && data.Length > 8 &&
                        data[0] == (byte)'E' && data[1] == (byte)'Y' && data[2] == (byte)'E' && data[3] == (byte)'1')
                    {
                        var fields = new List<string>(12);
                        int pos = 4;
                        while (pos < data.Length && fields.Count < 10)
                        {
                            int len = data[pos];
                            if (len <= 0 || pos + len > data.Length)
                                break;
                            fields.Add(Encoding.UTF8.GetString(data, pos + 1, len - 1));
                            pos += len;
                        }

                        if (fields.Count >= 9)
                        {
                            int players, maxPlayers;
                            int.TryParse(fields[7], out players);
                            int.TryParse(fields[8], out maxPlayers);
                            res.Online = true;
                            res.ServerName = fields[2];
                            res.Players = Math.Max(0, players);
                            res.MaxPlayers = Math.Max(0, maxPlayers);
                        }
                    }
                }
            }
            catch
            {
                res.Online = false;
            }
            return res;
        }
    }
}
