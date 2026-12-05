using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Entities;
using Infrastructure.Enums;
using Workflow.Enums;
using Services.Exceptions;
using API.Enums;
using API.Auth;
using API.Requests;
using API.Responses;

namespace Services;

public class ApiClient
{
    public ServerStatus ConnectionStatus {get; private set;} = ServerStatus.Unknown;
    private int? _currentUserID;
    private readonly TokenStore _tokenStore = null!;
    private readonly HttpClient _httpClient = null!;
    private readonly SemaphoreSlim _refreshLock = null!;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new JsonStringEnumConverter()
        }
    };

    public ApiClient(HttpClient httpClient)
    {
        _tokenStore = new();
        _httpClient = httpClient;
        _refreshLock = new(1, 1);
    }

    private ApiClient()
    {
        
    }

    private async Task SaveTokenResponse(TokenResponse response)
    {
        var accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(response.ExpiresIn);
        var tokens = new AuthenticationTokens(response.RefreshToken, response.AccessToken, accessTokenExpiresAt);
        await _tokenStore.SaveTokens(tokens);

        if (_currentUserID.HasValue && _tokenStore.PersistentStorageAvailable)
        {
            await _tokenStore.PersistRefreshToken(_currentUserID.Value, tokens.RefreshToken);
        }
    }

    private async Task<bool> RefreshToken(CancellationToken ct = default)
    {
        var tokens = await _tokenStore.GetTokens();

        if (tokens is null)
        {
            return false;
        }

        var refreshRequest = new RefreshRequest(tokens.RefreshToken);

        using (var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/auth/refresh"){Content = JsonContent.Create(refreshRequest)})
        {
            using (var response = await SendAndTrack(httpRequest, ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                    || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    await _tokenStore.ClearPersistedRefreshToken(_currentUserID!.Value);
                    await _tokenStore.ClearTokens();
                    return false;
                }

                var tokenResponse = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken: ct);

                if (tokenResponse is null)
                {
                    throw new InvalidOperationException("The tokens could not be refreshed");
                }

                await SaveTokenResponse(tokenResponse);
                return true;
            }
        }
    }

    private async Task<string?> GetAccessToken(CancellationToken ct = default)
    {
        var tokens = await _tokenStore.GetTokens();

        if (tokens is null)
        {
            return null;
        }

        if (!tokens.AccessTokenExpiresAt.HasValue
         || tokens.AccessTokenExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
        {
            if (!await RefreshToken(ct))
            {
                return null;
            }

            tokens = await _tokenStore.GetTokens();

            if (tokens is null)
            {   
                return null;
            }
        }

        return tokens.AccessToken;
    }

    private async Task<HttpResponseMessage> SendAndTrack(HttpRequestMessage request, CancellationToken ct = default)
    {
        try
        {
            var response = await _httpClient.SendAsync(request, ct);
            ConnectionStatus = ServerStatus.Online;
            return response;
        }

        catch (HttpRequestException)
        {
            ConnectionStatus = ServerStatus.Offline;
            throw new ServerUnavailableException();
        }

        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            ConnectionStatus = ServerStatus.Offline;
            throw new ServerUnavailableException();
        }
    }

    private async Task<HttpResponseMessage> SendAuthenticated(HttpRequestMessage request, CancellationToken ct = default)
    {
        if (ConnectionStatus == ServerStatus.Offline && !await CheckServerAvailability(ct))
        {
            throw new ServerUnavailableException();
        }

        var accessToken = await GetAccessToken(ct);

        if (accessToken is null)
        {
            if (_currentUserID is null || !await LoginWithPersistentTokenCore(_currentUserID.Value, ct))
            {
                throw new InvalidOperationException("User is not authenticated");
            }

            accessToken = await GetAccessToken(ct);
            
            if (accessToken is null)
            {
                throw new InvalidOperationException("Access token could not be obtained");
            }
        }

        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        return await SendAndTrack(request, ct);
    }

    private async Task<HttpResponseMessage> GetCurrentUserCore(CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Get, "api/users/me"))
        {
            return await SendAuthenticated(httpRequest, ct);
        }
    }

    private async Task<HttpResponseMessage> GetProjectCore(int projectID, CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Get, $"api/projects/{projectID}"))
        {
            return await SendAuthenticated(httpRequest, ct);
        }
    }

    private async Task<HttpResponseMessage> GetTaskCore(int taskID, CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Get, $"api/tasks/{taskID}"))
        {
            return await SendAuthenticated(httpRequest, ct);
        }
    }

    private async Task<HttpResponseMessage> GetTagCore(int tagID, CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Get, $"api/tags/{tagID}"))
        {
            return await SendAuthenticated(httpRequest, ct);
        }
    }

    private async Task<HttpResponseMessage> CreateActionCore(CreateActionRequest request, CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/actions"){Content = JsonContent.Create(request)})
        {
            return await SendAuthenticated(httpRequest, ct);
        }
    }

    private async Task<HttpResponseMessage> RegisterCore(RegisterRequest request, CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/users"){Content = JsonContent.Create(request)})
        {
            return await SendAndTrack(httpRequest, ct);
        }
    }

    private async Task<HttpResponseMessage> SendVersionsCore(int userActionID, SendVersionsRequest request, CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/actions/{userActionID}/versions"){Content = JsonContent.Create(request)})
        {
            return await SendAuthenticated(httpRequest, ct);
        }
    }

    private async Task<HttpResponseMessage> UploadProjectCore(UploadProjectRequest request, CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/projects"){Content = JsonContent.Create(request)})
        {
            return await SendAuthenticated(httpRequest, ct);
        }
    }

    private async Task<HttpResponseMessage> GetUserRemoteProjectsCore(int userID, CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Get, $"api/users/{userID}/projects"))
        {
            return await SendAuthenticated(httpRequest, ct);
        }
    }

    private async Task<HttpResponseMessage> GetProjectBatchCore(GetProjectBatchRequest request, CancellationToken ct = default)
    {
        using (var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/projects/batch"){Content = JsonContent.Create(request)})
        {
            return await SendAuthenticated(httpRequest, ct);
        }
    }

    private async Task<bool> LoginWithPersistentTokenCore(int userID, CancellationToken ct)
    {
        try
        {
            if (!await _tokenStore.LoadPersistedRefreshToken(userID))
            {
                await _tokenStore.ClearTokens();
                await SetCurrentUserID(null, ct);
                return false;
            }

            if (!await RefreshToken(ct))
            {
                await SetCurrentUserID(null, ct);
                return false;
            }

            using (var response = await GetCurrentUserCore(ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    await _tokenStore.ClearPersistedRefreshToken(userID);
                    await _tokenStore.ClearTokens();
                    await SetCurrentUserID(null, ct);
                    return false;
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                var userResponse = await response.Content.ReadFromJsonAsync<UserResponse>(cancellationToken: ct);

                if (userResponse is null)
                {
                    await _tokenStore.ClearTokens();
                    await SetCurrentUserID(null, ct);
                    return false;
                }

                await SetCurrentUserID(userID, ct);
                await UserService.UpdateInformation(userResponse.ID, userResponse.UserName, userResponse.Email);
                return true;
            }
        }

        catch (Exception e) when (e is not OperationCanceledException)
        {
            switch (e)
            {
                case ServerUnavailableException:
                case HttpRequestException:
                    throw new ServerUnavailableException();
                
                default:
                    await _tokenStore.ClearTokens();
                    await SetCurrentUserID(null, ct);
                    throw new InvalidOperationException("An unexpected error occurred during login.");
            }
        }
    }

    private async Task SetCurrentUserID(int? userID, CancellationToken ct = default)
    {
        _currentUserID = userID;
        await UserService.SwitchCurrentUser(_currentUserID);
    }

    public async Task<bool> CheckServerAvailability(CancellationToken ct = default)
    {
        using (var request = new HttpRequestMessage(HttpMethod.Get, "api/health"))
        {
            try
            {
                using var response = await SendAndTrack(request, ct);
                return response.IsSuccessStatusCode;
            }

            catch (ServerUnavailableException)
            {
                return false;
            }
        }
    }

    public async Task<bool> LoginWithCredentials(string username, string password, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            await SetCurrentUserID(null, ct);
            await _tokenStore.ClearTokens();
            var loginRequest = new LoginRequest(username, password);

            using (var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/auth/login?useCookies=false"){Content = JsonContent.Create(loginRequest)})
            {
                using (var response = await SendAndTrack(httpRequest, ct))
                {
                    if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                    || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        return false;
                    }

                    if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        throw new InexistentUserException();
                    }

                    var tokenResponse = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken: ct);

                    if (tokenResponse is null)
                    {
                        return false;
                    }

                    await SaveTokenResponse(tokenResponse);
                }
            }

            using (var response = await GetCurrentUserCore(ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    await _tokenStore.ClearTokens();
                    return false;
                }

                var userResponse = await response.Content.ReadFromJsonAsync<UserResponse>(cancellationToken: ct);

                if (userResponse is null)
                {
                    await _tokenStore.ClearTokens();
                    return false;
                }

                await UserService.StoreOrUpdate(userResponse.ID, userResponse.UserName, userResponse.Email);
                await SetCurrentUserID(userResponse.ID, ct);

                var tokens = await _tokenStore.GetTokens();
                if (tokens is not null && _tokenStore.PersistentStorageAvailable)
                {
                    await _tokenStore.PersistRefreshToken(userResponse.ID, tokens.RefreshToken);
                }

                return true;
            }
        }

        catch (Exception)
        {
            await SetCurrentUserID(null, ct);
            await _tokenStore.ClearTokens();
            throw;
        }

        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<bool> LoginWithPersistentToken(int userID, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            return await LoginWithPersistentTokenCore(userID, ct);
        }

        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task Logout(CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            await _tokenStore.ClearTokens();
            
            if (_currentUserID is not null)
            {   
                await _tokenStore.ClearPersistedRefreshToken(_currentUserID.Value);
            }

            await SetCurrentUserID(null, ct);
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<UserResponse> GetCurrentUser(CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            using (var response = await GetCurrentUserCore(ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    throw new Services.Exceptions.UnauthorizedAccessException();
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                var userResponse = await response.Content.ReadFromJsonAsync<UserResponse>(cancellationToken: ct);

                if (userResponse is null)
                {
                    throw new InvalidOperationException("User not found in HTTP response");
                }

                return userResponse;
            }
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<FullProjectResponse> GetProject(int projectID, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            using (var response = await GetProjectCore(projectID, ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    throw new Services.Exceptions.UnauthorizedAccessException();
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                var projectResponse = await response.Content.ReadFromJsonAsync<FullProjectResponse>(cancellationToken: ct);

                if (projectResponse is null)
                {
                    throw new InvalidOperationException("Project not found in HTTP response");
                }

                return projectResponse;
            }
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<TaskResponse> GetTask(int taskID, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            using (var response = await GetTaskCore(taskID, ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    throw new Services.Exceptions.UnauthorizedAccessException();
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                var taskResponse = await response.Content.ReadFromJsonAsync<TaskResponse>(cancellationToken: ct);

                if (taskResponse is null)
                {
                    throw new InvalidOperationException("Task not found in HTTP response");
                }

                return taskResponse;
            }
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<TagResponse> GetTag(int tagID, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            using (var response = await GetTagCore(tagID, ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    throw new Services.Exceptions.UnauthorizedAccessException();
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                var tagResponse = await response.Content.ReadFromJsonAsync<TagResponse>(cancellationToken: ct);

                if (tagResponse is null)
                {
                    throw new InvalidOperationException("Tag not found in HTTP response");
                }

                return tagResponse;
            }
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<bool> Register(string username, string email, string password, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            RegisterRequest request = new(username, email, password);

            using (var response = await RegisterCore(request, ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    return false;
                }

                if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                {
                    var registerConflictResponse = await response.Content.ReadFromJsonAsync<RegisterConflictResponse>(cancellationToken: ct);

                    if (registerConflictResponse is null)
                    {
                        throw new InvalidOperationException("Register conflict not found in HTTP response");
                    }

                    if (registerConflictResponse.Field == "username")
                    {
                        throw new DuplicateUserNameException();
                    }

                    if (registerConflictResponse.Field == "email")
                    {
                        throw new DuplicateEmailException();
                    }
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                var userResponse = await response.Content.ReadFromJsonAsync<UserResponse>(cancellationToken: ct);

                if (userResponse is null)
                {
                    return false;
                }
                
                await UserService.StoreOrUpdate(userResponse.ID, userResponse.UserName, userResponse.Email);
                return true;
            }
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<AffectedEntitiesResponse> CreateAction(int userID, int projectID, ActionType actionType, DomainEntityType targetType, int targetID, DomainEntityType? relatedEntityType, int? relatedEntityID, Change? change, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            CreateActionRequest request = new(userID, projectID, actionType, targetType, targetID, relatedEntityType, relatedEntityID, change);

            using (var response = await CreateActionCore(request, ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    throw new Services.Exceptions.UnauthorizedAccessException();
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                if (response.StatusCode != System.Net.HttpStatusCode.Created)
                {
                    throw new InvalidOperationException($"The requested action was rejected by the server with code: {response.StatusCode}.");
                }

                var affectedEntitiesResponse = await response.Content.ReadFromJsonAsync<AffectedEntitiesResponse>(cancellationToken: ct);

                if (affectedEntitiesResponse is null)
                {
                    throw new InvalidOperationException("Affected entities not found in HTTP response");
                }
                
                return affectedEntitiesResponse;
            }
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<string> SendVersions(int userActionID, Dictionary<EntityIdPair, int> versions, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            SendVersionsRequest request = new(versions);
            using (var response = await SendVersionsCore(userActionID, request, ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    throw new Services.Exceptions.UnauthorizedAccessException();
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                if (response.StatusCode != System.Net.HttpStatusCode.OK)
                {
                    throw new InvalidOperationException($"The entities were rejected by the server with code: {response.StatusCode}.");
                }

                var userActionStatus = await response.Content.ReadFromJsonAsync<string>(cancellationToken: ct);

                if (userActionStatus is null)
                {
                    throw new InvalidOperationException("Action status not found in HTTP response");
                }
                
                return userActionStatus;
            }
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<FullProjectResponse> UploadProject(string name, string description, ProjectStatus status, List<TaskItem> tasks, List<Tag> tags, List<TaskTagLink> taskTagLinks, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            List<CreateTaskRequest> createTaskRequests = [];
            foreach (var task in tasks)
            {
                createTaskRequests.Add(new(0, task.Name, task.Description, task.Status, task.Priority, task.DueDate));
            }

            List<CreateTagRequest> createTagRequests = [];
            foreach (var tag in tags)
            {
                createTagRequests.Add(new(0, tag.Name));
            }

            List<CreateTaskTagLinkRequest> createTaskTagLinkRequests = [];
            for (int i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                var taskTags = taskTagLinks
                    .Where(ttl => ttl.TaskID == task.ID)
                    .Join(
                        tags,
                        ttl => ttl.TagID,
                        t => t.ID,
                        (ttl, t) => t)
                    .ToList();
                
                foreach (var tag in taskTags)
                {
                    int index = tags.IndexOf(tag);
                    createTaskTagLinkRequests.Add(new(i, index));
                    Console.WriteLine($"({i}, {index})");
                }
            }

            UploadProjectRequest request = new(name, description, status, createTaskRequests, createTagRequests, createTaskTagLinkRequests);

            using (var response = await UploadProjectCore(request, ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    string error = await response.Content.ReadAsStringAsync(ct);
                    Console.WriteLine(error);
                    throw new Services.Exceptions.UnauthorizedAccessException();
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                {
                    var registerConflictResponse = await response.Content.ReadFromJsonAsync<RegisterConflictResponse>(cancellationToken: ct);

                    if (registerConflictResponse is null)
                    {
                        throw new InvalidOperationException("Register conflict not found in HTTP response");
                    }

                    if (registerConflictResponse.Field == "project")
                    {
                        throw new DuplicateProjectException();
                    }
                }

                var projectResponse = await response.Content.ReadFromJsonAsync<FullProjectResponse>(JsonOptions, cancellationToken: ct);

                if (projectResponse is null)
                {
                    throw new InvalidOperationException("Project not found in HTTP response");
                }

                return projectResponse;
            }
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<List<int>> GetUserRemoteProjectIDs(int userID, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            using (var response = await GetUserRemoteProjectsCore(userID, ct))
            {
                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                 || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    throw new Services.Exceptions.UnauthorizedAccessException();
                }

                if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                 || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                 || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    throw new ServerUnavailableException();
                }

                var projectIDs = await response.Content.ReadFromJsonAsync<List<int>>(cancellationToken: ct);

                if (projectIDs is null)
                {
                    throw new InvalidOperationException("Project IDs not found in HTTP response");
                }

                return projectIDs;
            }
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<List<FullProjectResponse>> GetProjectBatch(List<int> projectIDs, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);

        try
        {
            List<FullProjectResponse> projectResponses = [];

            foreach (var batch in projectIDs.Chunk(100))
            {
                Console.WriteLine($"Batch IDs: {String.Join(", ", batch.ToList())}");
                GetProjectBatchRequest request = new(batch.ToList());
                
                using (var response = await GetProjectBatchCore(request, ct))
                {
                    if (response.StatusCode == System.Net.HttpStatusCode.BadRequest
                    || response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        throw new Services.Exceptions.UnauthorizedAccessException();
                    }

                    if (response.StatusCode == System.Net.HttpStatusCode.InternalServerError
                    || response.StatusCode == System.Net.HttpStatusCode.BadGateway
                    || response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                    {
                        throw new ServerUnavailableException();
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new HttpRequestException($"Unexpected response from server: {response.StatusCode}");
                    }

                    var batchResponses = await response.Content.ReadFromJsonAsync<List<FullProjectResponse>>(JsonOptions, cancellationToken: ct);

                    if (batchResponses is null)
                    {
                        throw new InvalidOperationException("Projects not found in HTTP response");
                    }

                    projectResponses.AddRange(batchResponses);
                }
            }

            return projectResponses;
        }
        
        finally
        {
            _refreshLock.Release();
        }
    }
}
