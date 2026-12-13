using static GC.Web.DiscordPolls;

var roles = new Roles(1,2,3,4);
var a = new Row("First");
var b = new Row("Second");
void Check(bool condition)
{
    if (!condition) throw new Exception(Format([a,b],true));
}
for (int i=0;i<50;i++) a.Add(roles,[3]);
Check(Format([a,b],true).Contains("No winner"));
b.Add(roles,[3,4]);
Check(b.Members==0 && b.Voters==1 && Format([a,b],true).Contains("Winner · Second"));
a.Add(roles,[1,2,3,4]);
Check(a.Admins==1 && a.Moderators==0 && a.Members==50 && a.Voters==0);
Check(Format([a,b],true).Contains("Tie"));
b.Add(roles,[2,3,4]);
Check(b.Moderators==1 && b.Voters==1 && Format([a,b],true).Contains("Winner · Second"));
a.Add(roles,[2]);
a.Add(roles,[4]);
Check(Format([a,b],true).Contains("Winner · First"));
Check(!Format([a,b],false).Contains("Winner") && Format([a,b],false).Contains("Members 50 | Voters 1"));
Console.WriteLine("Poll scoring passed.");
Check(Commands().Length==2);
