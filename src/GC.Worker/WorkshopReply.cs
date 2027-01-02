using System.Text.RegularExpressions;

namespace GC.Worker;

// Workbench logs the API call, HTTP status and apiCode together. Only these
// known labels and bounded numbers may appear in the dashboard or diagnostics.
internal sealed record WorkshopReply(string Operation,string Status,string Code,int? Minutes,string Version,string Asset)
{
    internal bool Pending=>Operation=="CreateAssetUpload" && Status=="400" && Code=="assetVersionUploadPending";
    internal bool Cleanup=>Operation=="CancelAssetUpload" && (Status is "400" or "404") && Code=="ResourceNotFoundError";
    internal string Description
    {
        get
        {
            var label=Operation+" HTTP "+Status;
            if(Code.Length>0)label+=" · "+Code;
            if(Pending)
            {
                label+=" · Workshop is still processing "+(Version.Length>0?"v"+Version:"an earlier upload");
                if(Minutes is int n)label+=$" (~{n} min left when reported)";
            }
            return label;
        }
    }

    internal static bool ProcessingTimeout(string line)=>
        Regex.IsMatch(line,@"(?i)\bAsset processing took too long[.!]?\s+Please retry the upload\b");

    internal static WorkshopReply? Parse(string line)
    {
        if(!line.Contains("WorkshopApi/",StringComparison.OrdinalIgnoreCase) || line.Length>16384)return null;
        var match=Regex.Match(line,@"(?i)\bTYPE:\s*\[WorkshopApi/([A-Za-z]+)\].{0,180}?\bError Code:\s*([45]\d\d)\b");
        if(!match.Success)return null;
        var operation=match.Groups[1].Value switch
        {
            "CreateAssetUpload"=>"CreateAssetUpload","CancelAssetUpload"=>"CancelAssetUpload",
            "CompleteAssetUpload"=>"CompleteAssetUpload","FinishAssetUpload"=>"FinishAssetUpload",
            "WorkbenchGetAsset"=>"WorkbenchGetAsset","GetAssetUpload"=>"GetAssetUpload",
            "UploadAssetFileCommit"=>"UploadAssetFileCommit","CommitAssetUpload"=>"CommitAssetUpload",
            "UploadAssetFile"=>"UploadAssetFile","GetAssetProcessingStatus"=>"GetAssetProcessingStatus",
            "PublishAsset"=>"PublishAsset",_=>"Workshop request"
        };
        var code=Regex.Match(line,@"\bapiCode\s*[:=]\s*""(?:workshopApi\.)?([a-zA-Z]+)""").Groups[1].Value switch
        {
            "assetVersionUploadPending"=>"assetVersionUploadPending","assetVersionAlreadyExists"=>"assetVersionAlreadyExists",
            "assetNotPublished"=>"assetNotPublished","ResourceNotFoundError"=>"ResourceNotFoundError",
            "remoteRequestFailed"=>"remoteRequestFailed","accessDenied"=>"accessDenied",
            "assetVersionNotFound"=>"assetVersionNotFound","assetVersionNotLatest"=>"assetVersionNotLatest",
            "validationFailed"=>"validationFailed","invalidRequest"=>"invalidRequest",
            "assetVersionInvalid"=>"assetVersionInvalid","assetVersionNumberInvalid"=>"assetVersionNumberInvalid",
            "assetVersionUploadAlreadyExists"=>"assetVersionUploadAlreadyExists","notContributor"=>"notContributor",
            "invalidInput"=>"invalidInput","inputValidationFailed"=>"inputValidationFailed",
            "assetAlreadyExists"=>"assetAlreadyExists","assetVersionExists"=>"assetVersionExists",
            "InvalidParameterError"=>"InvalidParameterError","InvalidRequestError"=>"InvalidRequestError",
            "ValidationError"=>"ValidationError","BadRequestError"=>"BadRequestError",
            _=>""
        };
        var target=Regex.Match(line,@"(?i)\bVersion (\d{1,8}(?:\.\d{1,8}){2,3}) of asset ([0-9a-f]{16})\b");
        var timer=Regex.Match(line,@"(?i)\bApproximately\s+([0-9]{1,4})\s+minute(?:\(s\)|s)?\s+remaining until the upload times out\b");
        int? minutes=int.TryParse(timer.Groups[1].Value,out var n) && n<=1440?n:null;
        return new(operation,match.Groups[2].Value,code,minutes,target.Groups[1].Value,target.Groups[2].Value);
    }
}
