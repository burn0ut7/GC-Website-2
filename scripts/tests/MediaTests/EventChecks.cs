using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using GC.Infrastructure;
using GC.Web;
using Npgsql;
using NpgsqlTypes;

internal static class EventChecks
{
    private static void Check(bool pass,string reason)
    {
        if(!pass) throw new InvalidOperationException(reason);
    }

    private static async Task Expect(Task<HttpResponseMessage> request,HttpStatusCode expected)
    {
        using var response=await request;
        Check(response.StatusCode==expected,$"{response.RequestMessage?.RequestUri?.AbsolutePath}: expected {expected}, got {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    internal static async Task Run(HttpClient guest,HttpClient co,HttpClient player,HttpClient admin,
        NpgsqlDataSource web,Func<string,Task> sql,IConfiguration config)
    {
        var layers=new JsonArray();
        MissionMapLayers.Append(layers,"""
            GC_LobbyGameMode Example : "{A79C4E0A43DEB821}Prefabs/MP/Modes/GC_LobbyGameMode.et" {
             components {
              GC_LobbyManager "{6A137A39106A4973}" {
               m_aBriefings {
                GC_Briefing "{1}" {
                 m_iOrder 0
                 m_sTitle "Objective"
                 m_sContent "<p>Bridge</p><p>Delta</p>"
                 m_aFactionKeys { "BLUE" }
                }
                GC_Briefing "{2}" {
                 m_iOrder 1
                 m_sTitle "Enemy plan"
                 m_sContent "Brigade RED only"
                 m_aFactionKeys { "RED" }
                }
                GC_Briefing "{3}" {
                 m_iOrder 2
                 m_sContent "Secret"
                 m_eAudience HIDDEN
                }
                GC_Briefing "{4}" {
                 m_iOrder 3
                 m_sContent "Waiting room"
                 m_eAudience LISTED_AND_UNASSIGNED
                }
                GC_Briefing "{5}" {
                 m_iOrder 4
                 m_sContent "After match"
                 m_eShowAtGameModeState POSTGAME
                }
               }
              }
             }
             coords 12 1 16
             {
              PerceptionManager "child" {
               ID "A79C4E0A43DEB826"
              }
             }
            }
            GenericEntity Objective : "{924D4B5FA0B24B22}Prefabs/Marker.et" {
             coords 100 0 200
             components {
              GC_BriefingMarkerComponent "{1}" {
               m_aFactionKeys { "RED" }
               m_sDescription "Red rally"
              }
             }
            }
            """);
        Check(layers.Count==3 && !layers.ToJsonString().Contains("Secret"),"Pre-event layer restrictions");
        const string mission="88888888-8888-8888-8888-888888888888",scenario="7890AAAA2222FFFF";
        static object Seat(string faction,int index,string name)=>new {faction,index,name,group="Group 1",callsign="Bravo",prefab="{ABCDEF1234567890}Roles/Test.et",
            callsignIndices=new {company=0,platoon=2,squad=1}};
        var metadata=JsonSerializer.Serialize(new {
            data=new {world="{1122334455667788}World.ent",generated=new {playerSlots=new[]{
                Seat("BLUE",0,"CO"),Seat("BLUE",1,"Rifleman"),Seat("RED",0,"CO"),Seat("BLUE",2,"Medic")}}},
            snapshot=new {briefingLayers=layers}
        });
        await sql($"""
            INSERT INTO gc.catalog_sources(repository,branch) VALUES ('fixture/events','dev');
            INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash,listed,available)
            VALUES ('{mission}','fixture/events','{scenario}','1122334455667788','fixture','Exercise','Author','',ARRAY[]::text[],'{metadata}','test',true,true);
            UPDATE gc.game_identity_observations SET from_game_server=true WHERE steam_id='76561198000000011';
            """);
        const string image="/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/2wBDAQMEBAUEBQkFBQkUDQsNFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBT/wAARCAACAAIDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwD8qqKKKAP/2Q==";
        var photo=new {alt="A <coast> & hills",image,preview=image};
        var now=DateTimeOffset.UtcNow;
        var entry=new {title="Event fixture",kind="Operation",startsAt=now.AddMinutes(10),endsAt=now.AddHours(2),description="Field <exercise>",
            revision=0,slotSettings=new {missionId=mission,gate="open"},photos=new[]{photo}};
        await Expect(co.PostAsJsonAsync("/api/events",entry),HttpStatusCode.Forbidden);
        await Expect(admin.PostAsJsonAsync("/api/events",entry with {photos=[photo with {image="PHN2Zz4="}]}),HttpStatusCode.BadRequest);
        await Expect(admin.PostAsJsonAsync("/api/events",entry),HttpStatusCode.NoContent);
        async Task<JsonElement> Event()=>(await guest.GetFromJsonAsync<JsonElement>("/api/events"))
            .GetProperty("events").EnumerateArray().Single(e=>e.GetProperty("title").GetString()==entry.title);
        var data=await Event();
        var eventId=data.GetProperty("id").GetGuid();
        var revision=data.GetProperty("revision").GetInt32();
        var page="/events/"+eventId;
        var path="/api"+page;
        var roster=path+"/roster";
        var briefing=path+"/briefing";
        var photoUrl="/api/events/photos/"+data.GetProperty("photos")[0].GetProperty("id").GetGuid();
        var html=await guest.GetStringAsync(page);
        Check(html.Contains("A &lt;coast&gt; &amp; hills") && !html.Contains("id=\"edit-event\"") && !html.Contains("{{mission}}"),"Public event preview");
        Check((await admin.GetStringAsync(page)).Contains("id=\"edit-event\"") && (await guest.GetByteArrayAsync(photoUrl+"?preview=true")).SequenceEqual(Convert.FromBase64String(image)),"Event editor and photos");
        Check(data.GetProperty("slots").GetInt32()==4 && !data.ToString().Contains("Red rally"),"Schedule leaked markers");
        string SeatPath(int slot)=>roster+"/"+slot+"?revision="+revision;
        await Expect(guest.PostAsync(SeatPath(0),null),HttpStatusCode.Unauthorized);
        await Expect(co.PostAsync(SeatPath(0),null),HttpStatusCode.NoContent);
        await Expect(player.PostAsync(SeatPath(1),null),HttpStatusCode.NoContent);
        var publicRoster=await guest.GetFromJsonAsync<JsonElement>(roster);
        Check(publicRoster.GetProperty("claims").GetProperty("0").GetProperty("claimId").ValueKind==JsonValueKind.Null &&
            !publicRoster.ToString().Contains("76561198") && !publicRoster.ToString().Contains("Bridge"),"Roster identity or page leak");
        await Expect(player.GetAsync(briefing+"?faction=BLUE"),HttpStatusCode.Forbidden);
        await Expect(co.GetAsync(briefing+"?faction=RED"),HttpStatusCode.Forbidden);
        Check((await co.GetStringAsync(page+"/briefing")).Contains("orderDialog"),"Briefing shell");
        var board=await co.GetFromJsonAsync<JsonElement>(briefing+"?faction=BLUE");
        Check(board.GetProperty("canEdit").GetBoolean() && board.GetProperty("initialPages")[0].GetProperty("content").GetString()=="Bridge\nDelta" &&
            board.GetProperty("initialMarkers").GetArrayLength()==0 && !board.ToString().Contains("RED"),"Faction seed leaked or missing");
        var claim=board.GetProperty("slots")[1].GetProperty("claimId").GetGuid();
        string Grant(bool granted)=>roster+"/1/briefing-access?revision="+revision+"&granted="+granted+"&claimId="+claim;
        await Expect(co.PutAsync(Grant(true),null),HttpStatusCode.OK);
        var reader=await player.GetFromJsonAsync<JsonElement>(briefing+"?faction=BLUE&accessOnly=true");
        Check(!reader.GetProperty("canEdit").GetBoolean() && !reader.TryGetProperty("markers",out _) && reader.GetProperty("slots").ValueKind==JsonValueKind.Null,"Read-only invitation");
        await Expect(player.GetAsync(briefing+"?faction=RED"),HttpStatusCode.Forbidden);
        await Expect(co.PutAsync(Grant(false),null),HttpStatusCode.OK);
        await Expect(player.GetAsync(briefing+"?faction=BLUE&accessOnly=true"),HttpStatusCode.Forbidden);
        await Expect(co.PutAsync(Grant(true),null),HttpStatusCode.OK);
        var marker=new {iconResource="UI/Textures/Icons/icons_mapMarkersUI.imageset",iconName="circle-2",label="Blue rally",
            position=new[]{100,0,300},rotation=0,size=48,minSize=0,worldScale=false,color=4294967295L};
        var orders=new {order=0,title="Objective",content="Take the hill"};
        var edit=new {missionId=mission,eventRevision=revision,revision=0,faction="BLUE",markers=new[]{marker},shapes=Array.Empty<object>(),
            pages=new[]{orders,new {order=100,title="Command",content="Callsigns"}}};
        await Expect(player.PutAsJsonAsync(briefing,edit),HttpStatusCode.Forbidden);
        await Expect(co.PutAsJsonAsync(briefing,edit with {pages=[orders with {content="<img src=x>"}]}),HttpStatusCode.BadRequest);
        await Expect(co.PutAsJsonAsync(briefing,edit with {pages=[orders with {order=1}]}),HttpStatusCode.Conflict);
        await Expect(co.PutAsJsonAsync(briefing,edit),HttpStatusCode.OK);
        await Expect(co.PutAsJsonAsync(briefing,edit),HttpStatusCode.Conflict);
        var red=await admin.GetFromJsonAsync<JsonElement>(briefing+"?faction=RED");
        Check(red.GetProperty("initialMarkers").GetArrayLength()==1 && !red.ToString().Contains("Blue rally") && !red.ToString().Contains("Take the hill"),"Other team received edits");

        var load="/api/game/events/"+scenario+"/briefing";
        async Task<HttpResponseMessage> Game(string uri)
        {
            using var req=new HttpRequestMessage(HttpMethod.Get,uri);
            req.Headers.Authorization=new("Bearer",config["GameControl:ApiKey"]);
            return await guest.SendAsync(req);
        }
        await Expect(guest.GetAsync(load),HttpStatusCode.Unauthorized);
        await Expect(Game(load.Replace(scenario,"7890AAAA2222FFFE")+"?eventId="+eventId),HttpStatusCode.NotFound);
        using(var payload=await Game(load))
        {
            payload.EnsureSuccessStatusCode();
            var wire=await payload.Content.ReadFromJsonAsync<JsonElement>();
            Check(wire.GetProperty("eventTitle").GetString()==entry.title,"Missing public event title on game handoff");
            var seats=wire.GetProperty("reservations");
            var item=seats[0];
            Check(seats.GetArrayLength()==1 && wire.GetProperty("unlinked").GetInt32()==1 &&
                item.GetProperty("armaUid").GetGuid()==Guid.Parse("66666666-6666-6666-6666-666666666666") &&
                item.GetProperty("steamId").GetString()=="76561198000000011" && item.GetProperty("unitIndex").GetInt32()==0 &&
                item.GetProperty("platoon").GetInt32()==2 && !wire.ToString().Contains("claimId"),"Unsafe account binding");
            var blueWire=wire.GetProperty("factions")[0];
            Check(blueWire.GetProperty("pages").GetArrayLength()==2 && blueWire.GetProperty("markers")[0].GetProperty("color").GetInt32()==-1
                && !wire.GetProperty("factions")[1].ToString().Contains("Take the hill"),"Wrong game briefing");
        }
        // Automatic launch is immutable, with identity resolution at delivery time.
        var requestId=Guid.NewGuid();
        var requester=new DefaultHttpContext{User=new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier,Guid.NewGuid().ToString())],"fixture"))};
        await using(var conn=await web.OpenConnectionAsync())
        await using(var tx=await conn.BeginTransactionAsync())
        {
            var snapshot=await EventLaunch.Snapshot(requester,eventId,Guid.Parse(mission),requestId,conn,tx);
            Check(!snapshot.Contains("76561198") && !snapshot.Contains("66666666-6666"),"A personal game identity was persisted");
            await using var insert=new NpgsqlCommand("""
                INSERT INTO gc.mission_launch_requests(request_id,server_id,catalog_id,requester_identity,status,manifest,briefing_snapshot)
                VALUES($1,$2,$3,'fixture','completed','{}',$4)
                """,conn,tx);
            insert.Parameters.AddWithValue(requestId);
            insert.Parameters.AddWithValue(Integrations.GameServer(config));
            insert.Parameters.AddWithValue(Guid.Parse(mission));
            insert.Parameters.AddWithValue(NpgsqlDbType.Jsonb,snapshot);
            await insert.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        await Expect(co.PutAsJsonAsync(briefing,edit with {revision=1,pages=[orders with {content="Changed after launch"}]}),HttpStatusCode.OK);
        using var frozen=await Game("/api/game/launch/"+requestId+"/briefing");
        var first=await frozen.Content.ReadAsStringAsync();
        Check(frozen.IsSuccessStatusCode && first.Contains("Take the hill") && !first.Contains("Changed after launch") && !first.Contains("claimId"),"Snapshot was changed");
        using var manual=await Game(load+"?eventId="+eventId);
        Check((await manual.Content.ReadAsStringAsync()).Contains("Changed after launch"),"Manual event reload did not refresh orders");
        await Expect(player.PostAsync(SeatPath(0)+"&replace="+claim,null),HttpStatusCode.Conflict);
        await Expect(player.GetAsync(briefing+"?faction=BLUE"),HttpStatusCode.OK);
        await Expect(player.PostAsync(SeatPath(3)+"&replace="+claim,null),HttpStatusCode.NoContent);
        await Expect(player.GetAsync(briefing+"?faction=BLUE"),HttpStatusCode.Forbidden);
        await Expect(player.DeleteAsync(SeatPath(3)),HttpStatusCode.NoContent);
        await Expect(player.PostAsync(SeatPath(1),null),HttpStatusCode.NoContent);
        await Expect(player.GetAsync(briefing+"?faction=BLUE"),HttpStatusCode.Forbidden);
        await Expect(co.PutAsync(Grant(true),null),HttpStatusCode.Conflict);
        await Expect(co.DeleteAsync(SeatPath(1)+"&remove="+claim),HttpStatusCode.Forbidden);
        await Expect(admin.DeleteAsync(SeatPath(1)+"&remove="+claim),HttpStatusCode.Conflict);
        var latest=(await admin.GetFromJsonAsync<JsonElement>(roster)).GetProperty("claims").GetProperty("1").GetProperty("claimId").GetGuid();
        await Expect(admin.DeleteAsync(SeatPath(1)+"&remove="+latest),HttpStatusCode.NoContent);
        var command=new {missionId=mission,eventRevision=revision,revision=2,faction="BLUE",slot=3};
        await Expect(co.PutAsJsonAsync(briefing+"/commander",command),HttpStatusCode.Forbidden);
        await Expect(admin.PutAsJsonAsync(briefing+"/commander",command with {slot=2}),HttpStatusCode.BadRequest);
        await Expect(admin.PutAsJsonAsync(briefing+"/commander",command),HttpStatusCode.OK);
        await Expect(co.GetAsync(briefing+"?faction=BLUE"),HttpStatusCode.Forbidden);
        await Expect(admin.PutAsJsonAsync(path,entry with {revision=revision,photos=[]}),HttpStatusCode.NoContent);
        await Expect(guest.GetAsync(photoUrl),HttpStatusCode.NotFound);
        await Expect(admin.DeleteAsync(path+"?revision="+(revision+1)),HttpStatusCode.NoContent);
        await sql($"DELETE FROM gc.mission_launch_requests WHERE request_id='{requestId}'; DELETE FROM gc.catalog_missions WHERE id='{mission}'; DELETE FROM gc.catalog_sources WHERE repository='fixture/events'; UPDATE gc.game_identity_observations SET from_game_server=false WHERE steam_id='76561198000000011'");
        Console.WriteLine("PASS event photos, role access, safe swaps, private faction orders, reservations, frozen launch and explicit game reload");
    }
}
