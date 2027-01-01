using System;
using WebApplication2.DTOs;

namespace WebApplication2.Services.Interfaces
{
    public interface ISoothingMediaService
    {
        SoothingMediaDto SaveSoothingMedia(int childId, int parentId, string originalFileName, string contentType, byte[] fileData, int? durationSeconds);
        SoothingMediaDto GetSoothingMedia(int childId, int callerUserId);
        Tuple<string, string, string> GetMediaFileForStream(int childId, int callerUserId);
        bool DeleteSoothingMedia(int childId, int parentId);
    }
}
