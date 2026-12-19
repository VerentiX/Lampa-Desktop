using System.Text.Json.Nodes;
using Lampa.Desktop.Models;
using Lampa.Desktop.Services;
internal static class RoutingTests
{
    public static void Run()
    {
        var profile = new ProxyProfile { ConfigJson = """[{"type":"socks","tag":"node","server":"127.0.0.1","server_port":9999}]""" };
        foreach (var mode in new[] {0,1,2,5})
        {
            var root = JsonNode.Parse(SingBoxConfigBuilder.Build(profile,10809,false, activePriority: mode == 5 ? 5 : 0,
                customProxyDomains: ["force.ru"], customDirectDomains: ["allow.example"],
                useFullBlockList: mode == 0, routeExceptRussia: mode == 1, whitelistMode: mode == 5))!;
            var rules = root["route"]!["rules"]!.AsArray();
            if (rules[2]?["domain_suffix"]?[0]?.GetValue<string>() != "force.ru" ||
                rules[3]?["domain_suffix"]?[0]?.GetValue<string>() != "allow.example") throw new Exception("User rules lost priority");
            var dns = root["dns"]!["rules"]!.AsArray();
            if (dns[0]?["server"]?.GetValue<string>() != "dns-tunnel" || dns[1]?["server"]?.GetValue<string>() != "dns-direct") throw new Exception("User DNS precedence");
            var sets = root["route"]!["rule_set"]!.AsArray();
            if (mode != 5 && !sets.Any(x => x?["url"]?.GetValue<string>().EndsWith("/geosite-ru-blocked-all.srs") == true)) throw new Exception("Full blocked domain list missing");
            if (mode != 5 && sets.Any(x => x?["url"]?.GetValue<string>().Contains("hydraponique") == true)) throw new Exception("Unexpected Roscom source");
            if (mode == 1)
            {
                var blocked = rules.ToList().FindIndex(x => x?["rule_set"]?.ToJsonString() == "\"ru-blocked-all\"");
                var russian = rules.ToList().FindIndex(x => x?["rule_set"]?.ToJsonString().Contains("runet-category-ru") == true);
                if (blocked < 0 || russian <= blocked) throw new Exception("Blocked domains must precede RU TLDs");
            }
            if (mode is 0 or 2)
            {
                if (root["route"]!["final"]!.GetValue<string>() != "direct" || root["dns"]!["final"]!.GetValue<string>() != "dns-direct") throw new Exception("Default route/DNS must be direct");
                if (rules.Any(x => x?["domain_regex"] is not null)) throw new Exception("Catch-all proxy must be absent");
                if (mode == 0 && !sets.Any(x => x?["tag"]?.GetValue<string>() == "service-anthropic")) throw new Exception("AI service rules missing");
                if (!rules.Any(x => x?["ip_cidr"]?.ToJsonString().Contains("35.217.0.0/16") == true && x?["outbound"]?.GetValue<string>() == "proxy"))
                    throw new Exception("Discord voice subnets must use the proxy");
                if (!rules.Any(x => x?["process_name"]?.ToJsonString().Contains("Discord.exe") == true && x?["network"]?.GetValue<string>() == "udp" && x?["outbound"]?.GetValue<string>() == "proxy"))
                    throw new Exception("Discord UDP must use the proxy");
                if (!rules.Any(x => x?["port_range"]?.GetValue<string>() == "19294:19344" && x?["outbound"]?.GetValue<string>() == "proxy"))
                    throw new Exception("Discord media ports must use the proxy");
            }
            File.WriteAllText(Path.Combine("C:/Projects/LxBox/temp/route-check", $"generated-{mode}.json"), root.ToJsonString());
        }
        Console.WriteLine("PASS: four routing modes, custom priority, DNS overrides, sources and blocked RU precedence");
    }
}
