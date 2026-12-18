interface MovieSearchPayload {
  movieId: number;
  movieVersionId?: number;
  movieVersionRevision?: number;
}

type InteractiveSearchPayload = MovieSearchPayload;

export default InteractiveSearchPayload;
