using TomYum.Domain.Entities;

namespace TomYum.Domain.Repositories;

/// <summary>
/// Persistence port for <see cref="User"/> aggregates. Implemented in
/// <c>TomYum.Persistence</c>; the domain owns only this contract (Dependency
/// Inversion — see ADR-0001).
/// </summary>
public interface IUserRepository
{
    /// <summary>Loads a user by id, or <c>null</c> when none exists.</summary>
    Task<User?> GetByIdAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The names and countries of many players at once (a leaderboard's), by id; unknown ids are left out. Stores that
    /// can should answer in one query; this default asks one by one.
    /// </summary>
    async Task<IReadOnlyDictionary<int, UserName>> GetNamesAsync(IReadOnlyCollection<int> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var names = new Dictionary<int, UserName>();
        foreach (var id in ids.Distinct())
        {
            if (await GetByIdAsync(id, cancellationToken).ConfigureAwait(false) is { } user)
                names[id] = new UserName(user.Id, user.Username, user.Country);
        }
        return names;
    }

    /// <summary>Loads a user by exact username (case-insensitive), or <c>null</c>.</summary>
    Task<User?> GetByUsernameAsync(string username, CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads a user by canonical <see cref="User.SafeName"/> (see <see cref="User.MakeSafeName"/>),
    /// or <c>null</c>. This is the authoritative by-name lookup used at login.
    /// </summary>
    Task<User?> GetBySafeNameAsync(string safeName, CancellationToken cancellationToken = default);

    /// <summary>Whether a user already exists with the given canonical safe name.</summary>
    Task<bool> SafeNameExistsAsync(string safeName, CancellationToken cancellationToken = default);

    /// <summary>Whether a user already exists with the given email (case-insensitive).</summary>
    Task<bool> EmailExistsAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>Inserts a new user and returns it with its assigned id.</summary>
    Task<User> AddAsync(User user, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists changes to an existing user (matched by <see cref="User.Id"/>), returning the
    /// stored copy. Used for mutations such as privilege grants. Throws when no user with that id
    /// exists.
    /// </summary>
    Task<User> UpdateAsync(User user, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates only the <see cref="User.Country"/> field for the given user id.
    /// No-op when no user with that id exists.
    /// </summary>
    Task UpdateCountryAsync(int userId, string country, CancellationToken cancellationToken = default);
}

/// <summary>A player's name and country (two letters, as <see cref="User.Country"/>).</summary>
public sealed record UserName(int Id, string Username, string Country);
