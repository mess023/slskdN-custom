// <copyright file="SearchItemKey.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Search.API;

/// <summary>
///     Identifies one file in a search result by the exact response username and remote filename.
/// </summary>
public class SearchItemKey
{
    /// <summary>
    ///     Gets or sets the username of the response that holds the file.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    ///     Gets or sets the full remote filename of the file.
    /// </summary>
    public string? Filename { get; set; }
}
