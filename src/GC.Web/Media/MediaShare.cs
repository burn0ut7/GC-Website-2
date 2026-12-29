using System.Net;
using System.Text;

namespace GC.Web;

// Chat clients read the document head without running gallery JavaScript.
// Use the same public lookup as the viewer. Never put a signed CDN URL in HTML.
internal static class MediaShare
{
    const string Origin="https://new.globalconflicts.net";
    static readonly Lazy<string> Template=new(()=>File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Pages","media.html")));

    internal static async Task<IResult> Page(HttpContext http,CancellationToken ct)
    {
        MediaItem? item=null;
        if (Guid.TryParseExact(http.Request.Query["post"].ToString(),"D",out var id) &&
            http.RequestServices.GetService<MediaStore>() is {} store)
        {
            http.Response.Headers.CacheControl="no-store";
            item=(await store.Browse(null,null,null,null,id,0,1,ct)).Items.FirstOrDefault();
        }
        var title=item is null ? "Media" : item.Title.Length>0 ? item.Title :
            item.Kind switch { "photo"=>"Photo", "live"=>"Live stream", _=>"Video" };
        var description=item is null ? "Arma Reforger photos, videos and live streams from Global Conflicts." :
            string.Join(" · ",new[]{item.Creator,item.Mission,"Arma Reforger"}.Where(s=>!string.IsNullOrWhiteSpace(s)));
        var page=Origin+"/media"+(item is null?"":"?post="+item.Id);
        var file=Origin+"/api/media/"+item?.Id+"/file";
        var image=item switch
        {
            null=>Origin+"/community.jpg",
            {Provider:"discord",Kind:"photo"}=>file,
            {Provider:"site",Kind:"photo"}=>Origin+"/"+Uri.EscapeDataString(item.Key!)+".jpg",
            {Provider:"site"}=>Origin+"/intro-thumbnail.jpg",
            {Provider:"youtube"}=>"https://i.ytimg.com/vi/"+Uri.EscapeDataString(item.Key!)+"/hqdefault.jpg",
            {Provider:"twitch",Kind:"live"}=>"https://static-cdn.jtvnw.net/previews-ttv/live_user_"+
                Uri.EscapeDataString(item.Channel!)+"-640x360.jpg",
            _=>null
        };
        var head=new StringBuilder();
        void Meta(string key,string value,string attribute="property") =>
            head.AppendLine($"<meta {attribute}=\"{key}\" content=\"{WebUtility.HtmlEncode(value)}\">");
        head.AppendLine($"<title>{WebUtility.HtmlEncode(title)} — Global Conflicts</title>");
        Meta("description",description,"name");
        Meta("og:type",item?.Kind switch {"photo"=>"article","video" or "live"=>"video.other",_=>"website"});
        Meta("og:url",page);
        Meta("og:title",title);
        Meta("og:description",description);
        Meta("twitter:card",image is null?"summary":"summary_large_image","name");
        if (image is not null) Meta("og:image",image);
        if (item is {Provider:"discord",Kind:"video"}) Meta("og:video",file);
        return Results.Content(Template.Value.Replace("<!--media-share-->",head.ToString()),"text/html",Encoding.UTF8);
    }
}
